import CryptoKit
import Foundation
import Photos
import PhotosUI
import UniformTypeIdentifiers

enum StorageError: LocalizedError {
    case invalidRelativePath(String)
    case photoPermissionDenied
    case mediaExportFailed(String)
    case photoSaveFailed(String)

    var errorDescription: String? {
        switch self {
        case .invalidRelativePath(let path):
            return "Invalid relative path: \(path)"
        case .photoPermissionDenied:
            return "Photo Library add permission was denied. Enable it in Settings > CableDrop."
        case .mediaExportFailed(let detail):
            return "Failed to prepare media item: \(detail)"
        case .photoSaveFailed(let detail):
            return "Failed to save to Photos: \(detail)"
        }
    }
}

final class StorageManager: @unchecked Sendable {
    static let shared = StorageManager()

    private let fileManager = FileManager.default
    private let partialDirName = ".cabledrop_partial"

    var documentsDirectory: URL {
        fileManager.urls(for: .documentDirectory, in: .userDomainMask)[0]
    }

    var partialDirectory: URL {
        documentsDirectory.appendingPathComponent(partialDirName, isDirectory: true)
    }

    var stagingDirectory: URL {
        fileManager.temporaryDirectory.appendingPathComponent("CableDropStaging", isDirectory: true)
    }

    private init() {
        ensureDirectories()
    }

    func ensureDirectories() {
        try? fileManager.createDirectory(at: documentsDirectory, withIntermediateDirectories: true)
        try? fileManager.createDirectory(at: partialDirectory, withIntermediateDirectories: true)
        try? fileManager.createDirectory(at: stagingDirectory, withIntermediateDirectories: true)
    }

    // MARK: - Path Sanitization & Partial Resume Files

    func sanitizeRelativePath(_ rawPath: String) throws -> String {
        let normalized = rawPath.replacingOccurrences(of: "\\", with: "/")
        let components = normalized
            .split(separator: "/", omittingEmptySubsequences: true)
            .map(String.init)
            .filter { $0 != "." && $0 != ".." && !$0.isEmpty }

        guard !components.isEmpty else {
            throw StorageError.invalidRelativePath(rawPath)
        }
        return components.joined(separator: "/")
    }

    func partialFileURL(relativePath: String, fileSize: UInt64, modifiedUnixMs: Int64) -> URL {
        ensureDirectories()
        let keyInput = "\(relativePath)|\(fileSize)|\(modifiedUnixMs)"
        let digest = SHA256.hash(data: Data(keyInput.utf8))
        let keyHex = digest.prefix(16).map { String(format: "%02x", $0) }.joined()
        return partialDirectory.appendingPathComponent("\(keyHex).cdpart", isDirectory: false)
    }

    func existingFileSize(at url: URL) -> UInt64? {
        guard let attrs = try? fileManager.attributesOfItem(atPath: url.path),
              let size = attrs[.size] as? NSNumber else {
            return nil
        }
        return size.uint64Value
    }

    func computePrefixSHA256(url: URL, length: UInt64) throws -> (hasher: SHA256, digest: Data) {
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }

        var hasher = SHA256()
        var remaining = length

        while remaining > 0 {
            let toRead = Int(min(remaining, UInt64(WireProtocol.defaultChunkSize)))
            let chunk: Data? = try autoreleasepool {
                try handle.read(upToCount: toRead)
            }
            guard let chunk, !chunk.isEmpty else {
                break
            }
            hasher.update(data: chunk)
            remaining -= UInt64(chunk.count)
        }

        let snapshot = hasher
        let digest = Data(snapshot.finalize())
        return (hasher, digest)
    }

    func createSubdirectory(relativePath: String) throws -> URL {
        let clean = try sanitizeRelativePath(relativePath)
        let dirURL = documentsDirectory.appendingPathComponent(clean, isDirectory: true)
        try fileManager.createDirectory(at: dirURL, withIntermediateDirectories: true)
        return dirURL
    }

    func finalizeReceivedFile(
        partialURL: URL,
        relativePath: String,
        modifiedUnixMs: Int64
    ) throws -> URL {
        let clean = try sanitizeRelativePath(relativePath)
        let desiredURL = documentsDirectory.appendingPathComponent(clean, isDirectory: false)
        let parentDir = desiredURL.deletingLastPathComponent()
        try fileManager.createDirectory(at: parentDir, withIntermediateDirectories: true)

        let destinationURL = uniqueDestinationURL(for: desiredURL)
        try fileManager.moveItem(at: partialURL, to: destinationURL)

        if modifiedUnixMs > 0 {
            let modDate = Date(timeIntervalSince1970: Double(modifiedUnixMs) / 1000.0)
            try? fileManager.setAttributes([.modificationDate: modDate], ofItemAtPath: destinationURL.path)
        }
        return destinationURL
    }

    private func uniqueDestinationURL(for desiredURL: URL) -> URL {
        if !fileManager.fileExists(atPath: desiredURL.path) {
            return desiredURL
        }
        let dir = desiredURL.deletingLastPathComponent()
        let ext = desiredURL.pathExtension
        let stem = desiredURL.deletingPathExtension().lastPathComponent

        var counter = 2
        while true {
            let candidateName = ext.isEmpty ? "\(stem) (\(counter))" : "\(stem) (\(counter)).\(ext)"
            let candidate = dir.appendingPathComponent(candidateName, isDirectory: false)
            if !fileManager.fileExists(atPath: candidate.path) {
                return candidate
            }
            counter += 1
        }
    }

    // MARK: - Listing & Deleting Received Files

    func listReceivedFiles(existingRecords: [ReceivedFileRecord] = []) -> [ReceivedFileRecord] {
        ensureDirectories()
        let existingByURL = Dictionary(uniqueKeysWithValues: existingRecords.map { ($0.localURL.standardizedFileURL, $0) })

        guard let enumerator = fileManager.enumerator(
            at: documentsDirectory,
            includingPropertiesForKeys: [.isDirectoryKey, .fileSizeKey, .creationDateKey, .contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else {
            return []
        }

        let docsPath = documentsDirectory.standardizedFileURL.path
        var results: [ReceivedFileRecord] = []

        for case let fileURL as URL in enumerator {
            let stdURL = fileURL.standardizedFileURL
            if stdURL.lastPathComponent == partialDirName {
                enumerator.skipDescendants()
                continue
            }

            guard let values = try? stdURL.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey, .creationDateKey, .contentModificationDateKey]),
                  values.isDirectory != true else {
                continue
            }

            let relPath: String
            if stdURL.path.hasPrefix(docsPath + "/") {
                relPath = String(stdURL.path.dropFirst(docsPath.count + 1))
            } else {
                relPath = stdURL.lastPathComponent
            }

            let (isPhoto, isVideo) = classifyMedia(url: stdURL)
            let existing = existingByURL[stdURL]

            results.append(
                ReceivedFileRecord(
                    id: existing?.id ?? UUID(),
                    relativePath: relPath,
                    localURL: stdURL,
                    fileSize: UInt64(max(0, values.fileSize ?? 0)),
                    receivedAt: existing?.receivedAt ?? values.creationDate ?? values.contentModificationDate ?? Date(),
                    sha256Hex: existing?.sha256Hex,
                    isPhoto: isPhoto,
                    isVideo: isVideo,
                    savedToPhotos: existing?.savedToPhotos ?? false
                )
            )
        }

        return results.sorted { $0.receivedAt > $1.receivedAt }
    }

    func deleteReceivedFile(at url: URL) throws {
        try fileManager.removeItem(at: url)
    }

    func classifyMedia(url: URL) -> (isPhoto: Bool, isVideo: Bool) {
        guard let utType = UTType(filenameExtension: url.pathExtension) else {
            return (false, false)
        }
        let isVideo = utType.conforms(to: .movie) || utType.conforms(to: .video)
        let isPhoto = !isVideo && (utType.conforms(to: .image) || utType.conforms(to: .rawImage))
        return (isPhoto, isVideo)
    }

    // MARK: - Save Original-Quality Media to Photo Library

    func saveToPhotoLibrary(url: URL) async throws {
        let (isPhoto, isVideo) = classifyMedia(url: url)
        guard isPhoto || isVideo else {
            throw StorageError.photoSaveFailed("File is not a supported photo or video format.")
        }

        let status = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
        guard status == .authorized || status == .limited else {
            throw StorageError.photoPermissionDenied
        }

        let resourceType: PHAssetResourceType = isVideo ? .video : .photo
        let options = PHAssetResourceCreationOptions()
        options.originalFilename = url.lastPathComponent
        options.shouldMoveFile = false

        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            PHPhotoLibrary.shared().performChanges({
                let request = PHAssetCreationRequest.forAsset()
                request.addResource(with: resourceType, fileURL: url, options: options)
            }, completionHandler: { success, error in
                if let error {
                    continuation.resume(throwing: StorageError.photoSaveFailed(error.localizedDescription))
                } else if success {
                    continuation.resume(returning: ())
                } else {
                    continuation.resume(throwing: StorageError.photoSaveFailed("Unknown Photos save failure."))
                }
            })
        }
    }

    // MARK: - Preparing Picked Files / Folders

    func prepareDocumentURLs(_ urls: [URL]) -> [OutgoingFileItem] {
        var items: [OutgoingFileItem] = []

        for rootURL in urls {
            let didAccess = rootURL.startAccessingSecurityScopedResource()
            defer {
                if didAccess {
                    rootURL.stopAccessingSecurityScopedResource()
                }
            }

            let values = try? rootURL.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey])
            let isDir = values?.isDirectory ?? false

            if !isDir {
                let size = UInt64(max(0, values?.fileSize ?? 0))
                let modMs = Int64(((values?.contentModificationDate ?? Date()).timeIntervalSince1970) * 1000.0)
                items.append(
                    OutgoingFileItem(
                        sourceURL: rootURL,
                        relativePath: rootURL.lastPathComponent,
                        fileSize: size,
                        modifiedUnixMs: modMs,
                        isDirectory: false,
                        isTemporaryStagingFile: false,
                        securityScopedRootURL: rootURL
                    )
                )
            } else {
                let rootName = rootURL.lastPathComponent
                let rootPath = rootURL.standardizedFileURL.path
                var foundChild = false

                if let enumerator = fileManager.enumerator(
                    at: rootURL,
                    includingPropertiesForKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey],
                    options: [.skipsHiddenFiles]
                ) {
                    for case let childURL as URL in enumerator {
                        let stdChild = childURL.standardizedFileURL
                        guard let childVals = try? stdChild.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey]) else {
                            continue
                        }
                        if childVals.isDirectory == true {
                            continue
                        }
                        foundChild = true
                        let suffix = stdChild.path.hasPrefix(rootPath + "/")
                            ? String(stdChild.path.dropFirst(rootPath.count + 1))
                            : stdChild.lastPathComponent
                        let relPath = "\(rootName)/\(suffix)"
                        let size = UInt64(max(0, childVals.fileSize ?? 0))
                        let modMs = Int64(((childVals.contentModificationDate ?? Date()).timeIntervalSince1970) * 1000.0)

                        items.append(
                            OutgoingFileItem(
                                sourceURL: stdChild,
                                relativePath: relPath,
                                fileSize: size,
                                modifiedUnixMs: modMs,
                                isDirectory: false,
                                isTemporaryStagingFile: false,
                                securityScopedRootURL: rootURL
                            )
                        )
                    }
                }

                if !foundChild {
                    let modMs = Int64(((values?.contentModificationDate ?? Date()).timeIntervalSince1970) * 1000.0)
                    items.append(
                        OutgoingFileItem(
                            sourceURL: rootURL,
                            relativePath: rootName,
                            fileSize: 0,
                            modifiedUnixMs: modMs,
                            isDirectory: true,
                            isTemporaryStagingFile: false,
                            securityScopedRootURL: rootURL
                        )
                    )
                }
            }
        }

        return items
    }

    // MARK: - Preparing Picked Photos / Videos (Original Unedited Quality)

    func preparePhotoPickerResults(_ results: [PHPickerResult]) async throws -> [OutgoingFileItem] {
        ensureDirectories()
        var items: [OutgoingFileItem] = []

        for result in results {
            let item = try await stageOriginalPhotoPickerItem(result)
            items.append(item)
        }
        return items
    }

    private func stageOriginalPhotoPickerItem(_ result: PHPickerResult) async throws -> OutgoingFileItem {
        let provider = result.itemProvider
        let typeIdentifier = preferredOriginalTypeIdentifier(for: provider)

        return try await withCheckedThrowingContinuation { continuation in
            provider.loadFileRepresentation(forTypeIdentifier: typeIdentifier) { [weak self] tempURL, error in
                guard let self else {
                    continuation.resume(throwing: StorageError.mediaExportFailed("Storage manager unavailable"))
                    return
                }
                if let error {
                    continuation.resume(throwing: StorageError.mediaExportFailed(error.localizedDescription))
                    return
                }
                guard let tempURL else {
                    continuation.resume(throwing: StorageError.mediaExportFailed("No file URL returned by Photos picker"))
                    return
                }

                do {
                    let originalFilename = self.resolveOriginalFilename(
                        suggestedName: provider.suggestedName,
                        tempURL: tempURL
                    )
                    let batchFolder = self.stagingDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
                    try self.fileManager.createDirectory(at: batchFolder, withIntermediateDirectories: true)
                    let stagedURL = batchFolder.appendingPathComponent(originalFilename, isDirectory: false)

                    // On APFS, copyItem performs an instant copy-on-write clone with zero extra disk usage.
                    try self.fileManager.copyItem(at: tempURL, to: stagedURL)

                    let values = try stagedURL.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey])
                    let size = UInt64(max(0, values.fileSize ?? 0))
                    let modMs = Int64(((values.contentModificationDate ?? Date()).timeIntervalSince1970) * 1000.0)

                    let item = OutgoingFileItem(
                        sourceURL: stagedURL,
                        relativePath: originalFilename,
                        fileSize: size,
                        modifiedUnixMs: modMs,
                        isDirectory: false,
                        isTemporaryStagingFile: true,
                        securityScopedRootURL: nil
                    )
                    continuation.resume(returning: item)
                } catch {
                    continuation.resume(throwing: StorageError.mediaExportFailed(error.localizedDescription))
                }
            }
        }
    }

    private func preferredOriginalTypeIdentifier(for provider: NSItemProvider) -> String {
        if provider.hasItemConformingToTypeIdentifier(UTType.movie.identifier) {
            return UTType.movie.identifier
        }
        if provider.hasItemConformingToTypeIdentifier(UTType.rawImage.identifier) {
            return UTType.rawImage.identifier
        }
        if provider.hasItemConformingToTypeIdentifier(UTType.image.identifier) {
            return UTType.image.identifier
        }
        return provider.registeredTypeIdentifiers.first ?? UTType.item.identifier
    }

    private func resolveOriginalFilename(suggestedName: String?, tempURL: URL) -> String {
        let ext = tempURL.pathExtension
        if let suggested = suggestedName?.trimmingCharacters(in: .whitespacesAndNewlines), !suggested.isEmpty {
            let currentExt = (suggested as NSString).pathExtension
            if !currentExt.isEmpty {
                return suggested
            }
            if !ext.isEmpty {
                return "\(suggested).\(ext)"
            }
            return suggested
        }
        return tempURL.lastPathComponent
    }

    func cleanupStagedItem(_ item: OutgoingFileItem) {
        guard item.isTemporaryStagingFile else { return }
        let parent = item.sourceURL.deletingLastPathComponent()
        if parent.path.hasPrefix(stagingDirectory.path) {
            try? fileManager.removeItem(at: parent)
        } else {
            try? fileManager.removeItem(at: item.sourceURL)
        }
    }
}