import CryptoKit
import Foundation
import Network
import PhotosUI
import SwiftUI
import UIKit

@MainActor
final class CableDropServer: ObservableObject {
    @Published var connectionState: ConnectionState = .starting
    @Published var activeProgress: ActiveTransferProgress?
    @Published var queuedOutgoingItems: [OutgoingFileItem] = []
    @Published var receivedFiles: [ReceivedFileRecord] = []
    @Published var logs: [LogEntry] = []
    @Published var autoResumeOnReconnect: Bool = true
    @Published var isPreparingMedia: Bool = false
    @Published var alertMessage: String?

    private let networkQueue = DispatchQueue(label: "com.cabledrop.network", qos: .userInitiated)
    private let storage = StorageManager.shared

    private var listener: NWListener?
    private var activeConnection: FramedConnection?
    private var receiveTask: Task<Void, Never>?
    private var sendTask: Task<Void, Never>?
    private var keepaliveTask: Task<Void, Never>?

    private var controlMailbox = ControlMailbox()
    private let cancelState = CancellationFlag()

    private var isSendingBatch = false
    private var isAwaitingBatchAck = false
    private var isReceivingBatch = false

    init() {
        refreshReceivedFiles()
        startListener()
    }

    deinit {
        listener?.cancel()
        activeConnection?.cancel()
    }

    // MARK: - Listener Lifecycle (127.0.0.1:23456)

    func ensureListenerRunning() {
        switch connectionState {
        case .listening, .connected:
            if listener == nil {
                startListener()
            }
        case .starting, .error:
            startListener()
        }
    }

    func restartListener() {
        log("Restarting USB TCP server on 127.0.0.1:\(WireProtocol.usbPort)")
        teardownActiveConnection(reason: "Server restarted")
        listener?.cancel()
        listener = nil
        startListener()
    }

    private func startListener() {
        listener?.cancel()
        listener = nil
        connectionState = .starting

        do {
            let tcpOptions = NWProtocolTCP.Options()
            tcpOptions.noDelay = true
            tcpOptions.enableKeepalive = true
            tcpOptions.keepaliveIdle = 10
            tcpOptions.keepaliveInterval = 5
            tcpOptions.keepaliveCount = 3

            let params = NWParameters(tls: nil, tcp: tcpOptions)
            params.allowLocalEndpointReuse = true
            params.requiredLocalEndpoint = NWEndpoint.hostPort(
                host: NWEndpoint.Host("127.0.0.1"),
                port: NWEndpoint.Port(rawValue: WireProtocol.usbPort)!
            )

            let newListener = try NWListener(using: params)
            newListener.stateUpdateHandler = { [weak self] state in
                Task { @MainActor [weak self] in
                    self?.handleListenerState(state)
                }
            }
            newListener.newConnectionHandler = { [weak self] nwConnection in
                Task { @MainActor [weak self] in
                    self?.acceptIncomingConnection(nwConnection)
                }
            }

            listener = newListener
            newListener.start(queue: networkQueue)
        } catch {
            connectionState = .error("Failed to bind 127.0.0.1:\(WireProtocol.usbPort): \(error.localizedDescription)")
            log("Listener error: \(error.localizedDescription)", isError: true)
        }
    }

    private func handleListenerState(_ state: NWListener.State) {
        switch state {
        case .ready:
            if !connectionState.isConnected {
                connectionState = .listening
            }
            log("Listening on 127.0.0.1:\(WireProtocol.usbPort) (USB via usbmuxd)")
        case .failed(let error):
            connectionState = .error("USB listener failed: \(error.localizedDescription)")
            log("Listener failed: \(error.localizedDescription)", isError: true)
            listener?.cancel()
            listener = nil
        case .cancelled:
            if !connectionState.isConnected {
                connectionState = .error("USB listener stopped")
            }
        case .waiting(let error):
            log("Listener waiting: \(error.localizedDescription)")
        default:
            break
        }
    }

    private func acceptIncomingConnection(_ nwConnection: NWConnection) {
        if activeConnection != nil {
            log("Replacing previous USB connection with new peer")
            teardownActiveConnection(reason: "Replaced by new connection")
        }

        let framed = FramedConnection(connection: nwConnection, queue: networkQueue)
        activeConnection = framed
        controlMailbox = ControlMailbox()
        cancelState.reset()

        let connId = framed.id
        framed.start { [weak self] state in
            Task { @MainActor [weak self] in
                self?.handleConnectionState(state, connectionId: connId)
            }
        }
    }

    private func handleConnectionState(_ state: NWConnection.State, connectionId: UUID) {
        guard activeConnection?.id == connectionId else { return }

        switch state {
        case .ready:
            log("USB TCP socket connected; performing HELLO handshake...")
            startSessionLoops(for: activeConnection!)
        case .failed(let error):
            log("USB connection failed: \(error.localizedDescription)", isError: true)
            teardownActiveConnection(reason: error.localizedDescription)
        case .cancelled:
            teardownActiveConnection(reason: "Disconnected")
        default:
            break
        }
    }

    private func startSessionLoops(for conn: FramedConnection) {
        receiveTask?.cancel()
        keepaliveTask?.cancel()

        let deviceName = UIDevice.current.name
        let connId = conn.id

        receiveTask = Task { [weak self] in
            guard let self else { return }
            do {
                let hello = HelloPayload(
                    version: WireProtocol.version,
                    platform: .iOS,
                    deviceName: deviceName
                )
                try await conn.sendFrame(hello.toFrame())

                let peerHelloFrame = try await conn.readFrame()
                guard peerHelloFrame.type == .hello else {
                    throw WireError.unexpectedFrame(expected: "HELLO", actual: peerHelloFrame.type)
                }
                let peerHello = try HelloPayload.decode(from: peerHelloFrame.payload)
                guard peerHello.version == WireProtocol.version else {
                    throw WireError.unsupportedVersion(peerHello.version)
                }

                await MainActor.run {
                    guard self.activeConnection?.id == connId else { return }
                    self.connectionState = .connected(peerName: peerHello.deviceName, platform: peerHello.platform)
                    self.log("Connected to \(peerHello.deviceName) (\(peerHello.platform.displayName))")
                    self.startKeepalive(for: conn)
                    if self.autoResumeOnReconnect && !self.queuedOutgoingItems.isEmpty {
                        self.log("Auto-resuming \(self.queuedOutgoingItems.count) queued item(s)")
                        self.startSendingQueue()
                    }
                }

                try await self.runReceiveLoop(on: conn)
            } catch {
                await MainActor.run {
                    guard self.activeConnection?.id == connId else { return }
                    let message = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
                    self.log("Session ended: \(message)", isError: !(error is CancellationError))
                    self.teardownActiveConnection(reason: message)
                }
            }
        }
    }

    private func startKeepalive(for conn: FramedConnection) {
        keepaliveTask?.cancel()
        keepaliveTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(10))
                guard !Task.isCancelled else { break }
                let isBusy = await MainActor.run {
                    guard let self else { return true }
                    return self.isSendingBatch || self.isReceivingBatch
                }
                if !isBusy {
                    let nowMs = Int64(Date().timeIntervalSince1970 * 1000.0)
                    do {
                        try await conn.sendFrame(PingPongPayload(timestampMs: nowMs).toFrame(type: .ping))
                    } catch {
                        break
                    }
                }
            }
        }
    }

    private func teardownActiveConnection(reason: String) {
        let mailbox = controlMailbox
        Task { await mailbox.fail(WireError.connectionClosed) }

        cancelState.cancel(reason: reason)
        keepaliveTask?.cancel()
        keepaliveTask = nil
        receiveTask?.cancel()
        receiveTask = nil
        sendTask?.cancel()
        sendTask = nil

        activeConnection?.cancel()
        activeConnection = nil

        isSendingBatch = false
        isAwaitingBatchAck = false
        isReceivingBatch = false
        setActiveProgress(nil)

        if listener != nil {
            connectionState = .listening
        }
    }

    // MARK: - Idle Timer Control (Awake ONLY While Transfer Active)

    private func setActiveProgress(_ progress: ActiveTransferProgress?) {
        activeProgress = progress
        UIApplication.shared.isIdleTimerDisabled = (progress != nil)
    }

    // MARK: - User Actions (Pick Files / Photos, Queue, Cancel, Save to Photos)

    func enqueuePickedDocuments(_ urls: [URL]) {
        guard !urls.isEmpty else { return }
        isPreparingMedia = true
        Task.detached(priority: .userInitiated) { [storage] in
            let prepared = storage.prepareDocumentURLs(urls)
            await MainActor.run { [weak self] in
                guard let self else { return }
                self.isPreparingMedia = false
                guard !prepared.isEmpty else { return }
                self.queuedOutgoingItems.append(contentsOf: prepared)
                self.log("Queued \(prepared.count) file(s)/folder(s) from Files")
                if self.connectionState.isConnected && !self.isSendingBatch && !self.isReceivingBatch {
                    self.startSendingQueue()
                }
            }
        }
    }

    func enqueuePickedPhotos(_ results: [PHPickerResult]) {
        guard !results.isEmpty else { return }
        isPreparingMedia = true
        Task.detached(priority: .userInitiated) { [storage] in
            do {
                let prepared = try await storage.preparePhotoPickerResults(results)
                await MainActor.run { [weak self] in
                    guard let self else { return }
                    self.isPreparingMedia = false
                    guard !prepared.isEmpty else { return }
                    self.queuedOutgoingItems.append(contentsOf: prepared)
                    self.log("Queued \(prepared.count) original-quality photo/video item(s)")
                    if self.connectionState.isConnected && !self.isSendingBatch && !self.isReceivingBatch {
                        self.startSendingQueue()
                    }
                }
            } catch {
                await MainActor.run { [weak self] in
                    guard let self else { return }
                    self.isPreparingMedia = false
                    self.alertMessage = error.localizedDescription
                    self.log(error.localizedDescription, isError: true)
                }
            }
        }
    }

    func startSendingQueue() {
        guard let conn = activeConnection, connectionState.isConnected else {
            alertMessage = "Connect your iPhone to your Windows PC with a USB cable and launch CableDrop on Windows."
            return
        }
        guard !queuedOutgoingItems.isEmpty else { return }
        guard !isSendingBatch && !isReceivingBatch else { return }

        isSendingBatch = true
        cancelState.reset()

        let itemsSnapshot = queuedOutgoingItems
        let mailbox = controlMailbox
        let cancelFlag = cancelState

        sendTask = Task { [weak self] in
            guard let self else { return }
            await self.performSendBatch(items: itemsSnapshot, on: conn, mailbox: mailbox, cancelFlag: cancelFlag)
        }
    }

    func clearOutgoingQueue() {
        guard !isSendingBatch else { return }
        for item in queuedOutgoingItems {
            storage.cleanupStagedItem(item)
        }
        queuedOutgoingItems.removeAll()
        log("Cleared outgoing queue")
    }

    func cancelActiveTransfer() {
        guard isSendingBatch || isReceivingBatch else { return }
        cancelState.cancel(reason: "Cancelled on iPhone")
        log("Cancelling active transfer...")

        if let conn = activeConnection {
            Task {
                try? await conn.sendFrame(CancelPayload(reason: "Cancelled on iPhone").toFrame())
            }
        }
    }

    func refreshReceivedFiles() {
        receivedFiles = storage.listReceivedFiles(existingRecords: receivedFiles)
    }

    func deleteReceivedFile(_ record: ReceivedFileRecord) {
        do {
            try storage.deleteReceivedFile(at: record.localURL)
            receivedFiles.removeAll { $0.id == record.id }
            log("Deleted \(record.relativePath)")
        } catch {
            alertMessage = error.localizedDescription
            log("Delete failed: \(error.localizedDescription)", isError: true)
        }
    }

    func saveRecordToPhotos(_ record: ReceivedFileRecord) {
        Task {
            do {
                try await storage.saveToPhotoLibrary(url: record.localURL)
                if let idx = receivedFiles.firstIndex(where: { $0.id == record.id }) {
                    receivedFiles[idx].savedToPhotos = true
                }
                log("Saved \(record.fileName) to Photo Library in original quality")
            } catch {
                alertMessage = error.localizedDescription
                log("Save to Photos failed: \(error.localizedDescription)", isError: true)
            }
        }
    }

    func saveAllMediaToPhotos() {
        let unsaved = receivedFiles.filter { $0.isMedia && !$0.savedToPhotos }
        guard !unsaved.isEmpty else { return }

        Task {
            var savedCount = 0
            for record in unsaved {
                do {
                    try await storage.saveToPhotoLibrary(url: record.localURL)
                    if let idx = receivedFiles.firstIndex(where: { $0.id == record.id }) {
                        receivedFiles[idx].savedToPhotos = true
                    }
                    savedCount += 1
                } catch {
                    alertMessage = error.localizedDescription
                    log("Save to Photos failed for \(record.fileName): \(error.localizedDescription)", isError: true)
                    break
                }
            }
            if savedCount > 0 {
                log("Saved \(savedCount) media item(s) to Photo Library")
            }
        }
    }

    // MARK: - Outgoing Batch Transfer (Disk -> Socket Streaming)

    private func performSendBatch(
        items: [OutgoingFileItem],
        on conn: FramedConnection,
        mailbox: ControlMailbox,
        cancelFlag: CancellationFlag
    ) async {
        let batchId = UUID()
        let totalBytes = items.reduce(UInt64(0)) { $0 + $1.fileSize }
        let totalCount = items.count
        var batchCompletedBytes: UInt64 = 0
        var sessionWireBytes: UInt64 = 0
        let transferStartTime = CFAbsoluteTimeGetCurrent()
        var lastUIUpdateTime: CFAbsoluteTime = 0
        var smoothedSpeed: Double = 0
        var deferredForIncoming = false

        defer {
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.isSendingBatch = false
                self.isAwaitingBatchAck = false
                if !self.isReceivingBatch {
                    self.setActiveProgress(nil)
                }
            }
        }

        do {
            setActiveProgress(
                ActiveTransferProgress(
                    direction: .sending,
                    currentFileName: items.first?.relativePath ?? "",
                    currentFileIndex: 1,
                    totalFileCount: totalCount,
                    currentFileBytes: 0,
                    currentFileTotalBytes: items.first?.fileSize ?? 0,
                    batchBytesTransferred: 0,
                    batchTotalBytes: totalBytes,
                    speedBytesPerSec: 0,
                    etaSeconds: nil,
                    statusMessage: "Starting batch (\(totalCount) item(s))..."
                )
            )

            isAwaitingBatchAck = true
            let batchStart = BatchStartPayload(
                batchId: batchId,
                fileCount: UInt32(totalCount),
                totalBytes: totalBytes
            )
            try await conn.sendFrame(batchStart.toFrame())

            let ackFrame = try await mailbox.nextFrame()
            isAwaitingBatchAck = false

            if ackFrame.type == .cancel {
                let cancelPayload = try CancelPayload.decode(from: ackFrame.payload)
                throw WireError.remoteCancelled(cancelPayload.reason)
            }
            guard ackFrame.type == .batchAck else {
                throw WireError.unexpectedFrame(expected: "BATCH_ACK", actual: ackFrame.type)
            }
            let batchAck = try BatchAckPayload.decode(from: ackFrame.payload)
            if batchAck.status == .busy {
                deferredForIncoming = true
                log("Peer is busy; queued outgoing batch will start once idle")
                return
            }

            for (index, item) in items.enumerated() {
                if cancelFlag.isCancelled {
                    throw WireError.remoteCancelled(cancelFlag.reason)
                }

                let fileIndex = UInt32(index)
                let offer = FileOfferPayload(
                    fileIndex: fileIndex,
                    fileSize: item.fileSize,
                    modifiedUnixMs: item.modifiedUnixMs,
                    isDirectory: item.isDirectory,
                    relativePath: item.relativePath
                )
                try await conn.sendFrame(offer.toFrame())

                let acceptFrame = try await mailbox.nextFrame()
                if acceptFrame.type == .cancel {
                    let cancelPayload = try CancelPayload.decode(from: acceptFrame.payload)
                    throw WireError.remoteCancelled(cancelPayload.reason)
                }
                guard acceptFrame.type == .fileAccept else {
                    throw WireError.unexpectedFrame(expected: "FILE_ACCEPT", actual: acceptFrame.type)
                }
                let accept = try FileAcceptPayload.decode(from: acceptFrame.payload)

                if accept.decision == .skip || accept.decision == .reject {
                    batchCompletedBytes += item.fileSize
                    removeCompletedQueuedItem(item)
                    continue
                }

                if item.isDirectory {
                    removeCompletedQueuedItem(item)
                    continue
                }

                let didAccessRoot = item.securityScopedRootURL?.startAccessingSecurityScopedResource() ?? false
                defer {
                    if didAccessRoot {
                        item.securityScopedRootURL?.stopAccessingSecurityScopedResource()
                    }
                }

                let handle = try FileHandle(forReadingFrom: item.sourceURL)
                defer { try? handle.close() }

                var hasher = SHA256()
                var startOffset: UInt64 = 0

                if accept.resumeOffset > 0 && accept.resumeOffset <= item.fileSize {
                    setActiveProgress(
                        ActiveTransferProgress(
                            direction: .sending,
                            currentFileName: item.relativePath,
                            currentFileIndex: index + 1,
                            totalFileCount: totalCount,
                            currentFileBytes: 0,
                            currentFileTotalBytes: item.fileSize,
                            batchBytesTransferred: batchCompletedBytes,
                            batchTotalBytes: totalBytes,
                            speedBytesPerSec: smoothedSpeed,
                            etaSeconds: nil,
                            statusMessage: "Verifying resume point (\(TransferFormatters.bytes(accept.resumeOffset)))..."
                        )
                    )

                    let (prefixHasher, prefixDigest) = try readAndHashPrefix(
                        handle: handle,
                        length: accept.resumeOffset,
                        cancelFlag: cancelFlag
                    )

                    if prefixDigest == accept.partialSha256 {
                        hasher = prefixHasher
                        startOffset = accept.resumeOffset
                        log("Resuming \(item.relativePath) from \(TransferFormatters.bytes(startOffset))")
                    } else {
                        try handle.seek(toOffset: 0)
                        hasher = SHA256()
                        startOffset = 0
                        log("Resume hash mismatch for \(item.relativePath); restarting from 0")
                    }
                }

                try await conn.sendFrame(FileStartPayload(fileIndex: fileIndex, startOffset: startOffset).toFrame())

                var offset = startOffset
                var chunkIndexStart = CFAbsoluteTimeGetCurrent()
                var windowBytes: UInt64 = 0

                while offset < item.fileSize {
                    if cancelFlag.isCancelled {
                        throw WireError.remoteCancelled(cancelFlag.reason)
                    }

                    let remaining = item.fileSize - offset
                    let toRead = Int(min(remaining, UInt64(WireProtocol.defaultChunkSize)))
                    let chunk: Data? = try autoreleasepool {
                        try handle.read(upToCount: toRead)
                    }
                    guard let chunk, !chunk.isEmpty else {
                        throw WireError.protocolViolation("Unexpected EOF while reading \(item.relativePath)")
                    }

                    hasher.update(data: chunk)
                    let chunkFrame = FileChunkPayload(fileIndex: fileIndex, offset: offset, data: chunk).toFrame()
                    try await conn.sendFrame(chunkFrame)

                    let chunkCount = UInt64(chunk.count)
                    offset += chunkCount
                    sessionWireBytes += chunkCount
                    windowBytes += chunkCount

                    let now = CFAbsoluteTimeGetCurrent()
                    if now - lastUIUpdateTime >= 0.1 || offset == item.fileSize {
                        let windowElapsed = max(0.001, now - chunkIndexStart)
                        let instantSpeed = Double(windowBytes) / windowElapsed
                        if windowElapsed >= 0.35 {
                            chunkIndexStart = now
                            windowBytes = 0
                        }
                        let overallSpeed = Double(sessionWireBytes) / max(0.001, now - transferStartTime)
                        smoothedSpeed = smoothedSpeed == 0 ? instantSpeed : (smoothedSpeed * 0.6 + instantSpeed * 0.4)
                        let effectiveSpeed = smoothedSpeed > 0 ? smoothedSpeed : overallSpeed
                        let totalTransferredNow = batchCompletedBytes + offset
                        let bytesLeft = totalBytes > totalTransferredNow ? (totalBytes - totalTransferredNow) : 0
                        let eta = effectiveSpeed > 1 ? Double(bytesLeft) / effectiveSpeed : nil

                        lastUIUpdateTime = now
                        setActiveProgress(
                            ActiveTransferProgress(
                                direction: .sending,
                                currentFileName: item.relativePath,
                                currentFileIndex: index + 1,
                                totalFileCount: totalCount,
                                currentFileBytes: offset,
                                currentFileTotalBytes: item.fileSize,
                                batchBytesTransferred: totalTransferredNow,
                                batchTotalBytes: totalBytes,
                                speedBytesPerSec: effectiveSpeed,
                                etaSeconds: eta,
                                statusMessage: "Streaming \(TransferFormatters.bytes(offset)) / \(TransferFormatters.bytes(item.fileSize))"
                            )
                        )
                    }
                }

                let fullHash = Data(hasher.finalize())
                setActiveProgress(
                    ActiveTransferProgress(
                        direction: .sending,
                        currentFileName: item.relativePath,
                        currentFileIndex: index + 1,
                        totalFileCount: totalCount,
                        currentFileBytes: item.fileSize,
                        currentFileTotalBytes: item.fileSize,
                        batchBytesTransferred: batchCompletedBytes + item.fileSize,
                        batchTotalBytes: totalBytes,
                        speedBytesPerSec: smoothedSpeed,
                        etaSeconds: nil,
                        statusMessage: "Verifying SHA-256 on PC..."
                    )
                )

                try await conn.sendFrame(FileEndPayload(fileIndex: fileIndex, sha256: fullHash).toFrame())

                let fileAckFrame = try await mailbox.nextFrame()
                if fileAckFrame.type == .cancel {
                    let cancelPayload = try CancelPayload.decode(from: fileAckFrame.payload)
                    throw WireError.remoteCancelled(cancelPayload.reason)
                }
                guard fileAckFrame.type == .fileAck else {
                    throw WireError.unexpectedFrame(expected: "FILE_ACK", actual: fileAckFrame.type)
                }
                let fileAck = try FileAckPayload.decode(from: fileAckFrame.payload)
                guard fileAck.status == .ok else {
                    throw WireError.protocolViolation("Peer rejected \(item.relativePath) (status \(fileAck.status.rawValue))")
                }

                batchCompletedBytes += item.fileSize
                removeCompletedQueuedItem(item)
                log("Sent & verified \(item.relativePath) (\(TransferFormatters.bytes(item.fileSize)))")
            }

            try await conn.sendFrame(BatchEndPayload(batchId: batchId, status: .completed).toFrame())
            let totalElapsed = max(0.001, CFAbsoluteTimeGetCurrent() - transferStartTime)
            let avgSpeed = Double(sessionWireBytes) / totalElapsed
            log("Batch complete: \(totalCount) item(s), avg \(TransferFormatters.speedMBps(avgSpeed))")
        } catch {
            if !deferredForIncoming {
                let message = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
                log("Send interrupted: \(message) — \(queuedOutgoingItems.count) item(s) kept for resume", isError: true)
                try? await conn.sendFrame(BatchEndPayload(batchId: batchId, status: .cancelled).toFrame())
            }
        }
    }

    private func removeCompletedQueuedItem(_ item: OutgoingFileItem) {
        if let idx = queuedOutgoingItems.firstIndex(where: { $0.id == item.id }) {
            let removed = queuedOutgoingItems.remove(at: idx)
            storage.cleanupStagedItem(removed)
        }
    }

    private nonisolated func readAndHashPrefix(
        handle: FileHandle,
        length: UInt64,
        cancelFlag: CancellationFlag
    ) throws -> (SHA256, Data) {
        try handle.seek(toOffset: 0)
        var hasher = SHA256()
        var remaining = length
        while remaining > 0 {
            if cancelFlag.isCancelled {
                throw WireError.remoteCancelled(cancelFlag.reason)
            }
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
        let copy = hasher
        return (hasher, Data(copy.finalize()))
    }

    // MARK: - Incoming Receive Loop (Socket -> Disk Streaming + SHA-256 + Resume)

    private func runReceiveLoop(on conn: FramedConnection) async throws {
        var activeReceive: IncomingBatchContext?

        while !Task.isCancelled {
            let frame = try await conn.readFrame()

            switch frame.type {
            case .ping:
                let ping = try PingPongPayload.decode(from: frame.payload)
                try await conn.sendFrame(ping.toFrame(type: .pong))

            case .pong:
                break

            case .batchAck, .fileAccept, .fileAck:
                await controlMailbox.deliver(frame)

            case .cancel:
                let cancelPayload = try CancelPayload.decode(from: frame.payload)
                cancelState.cancel(reason: cancelPayload.reason)
                if isSendingBatch {
                    await controlMailbox.deliver(frame)
                }
                if let rx = activeReceive {
                    rx.closeCurrentFile()
                    activeReceive = nil
                    isReceivingBatch = false
                    setActiveProgress(nil)
                    log("Incoming transfer cancelled by peer: \(cancelPayload.reason)")
                }

            case .batchStart:
                let batchStart = try BatchStartPayload.decode(from: frame.payload)
                if isSendingBatch && isAwaitingBatchAck {
                    // Glare tie-breaker: Windows (0x02) takes precedence; iOS yields and retries after.
                    let busyAck = BatchAckPayload(batchId: batchStart.batchId, status: .busy).toFrame()
                    await controlMailbox.deliver(busyAck)
                    isAwaitingBatchAck = false
                    isSendingBatch = false
                } else if isSendingBatch || isReceivingBatch {
                    try await conn.sendFrame(BatchAckPayload(batchId: batchStart.batchId, status: .busy).toFrame())
                    continue
                }

                cancelState.reset()
                isReceivingBatch = true
                activeReceive = IncomingBatchContext(batch: batchStart)
                try await conn.sendFrame(BatchAckPayload(batchId: batchStart.batchId, status: .accepted).toFrame())
                log("Receiving batch: \(batchStart.fileCount) item(s), \(TransferFormatters.bytes(batchStart.totalBytes))")
                setActiveProgress(
                    ActiveTransferProgress(
                        direction: .receiving,
                        currentFileName: "Preparing...",
                        currentFileIndex: 1,
                        totalFileCount: Int(batchStart.fileCount),
                        currentFileBytes: 0,
                        currentFileTotalBytes: 0,
                        batchBytesTransferred: 0,
                        batchTotalBytes: batchStart.totalBytes,
                        speedBytesPerSec: 0,
                        etaSeconds: nil,
                        statusMessage: "Starting receive..."
                    )
                )

            case .fileOffer:
                guard let rx = activeReceive else {
                    throw WireError.protocolViolation("FILE_OFFER received outside active batch")
                }
                let offer = try FileOfferPayload.decode(from: frame.payload)
                rx.closeCurrentFile()

                let cleanRelPath: String
                do {
                    cleanRelPath = try storage.sanitizeRelativePath(offer.relativePath)
                } catch {
                    try await conn.sendFrame(
                        FileAcceptPayload(
                            fileIndex: offer.fileIndex,
                            decision: .reject,
                            resumeOffset: 0,
                            partialSha256: FileAcceptPayload.zeroHash
                        ).toFrame()
                    )
                    continue
                }

                if offer.isDirectory {
                    _ = try storage.createSubdirectory(relativePath: cleanRelPath)
                    try await conn.sendFrame(
                        FileAcceptPayload(
                            fileIndex: offer.fileIndex,
                            decision: .accept,
                            resumeOffset: 0,
                            partialSha256: FileAcceptPayload.zeroHash
                        ).toFrame()
                    )
                    continue
                }

                let partialURL = storage.partialFileURL(
                    relativePath: cleanRelPath,
                    fileSize: offer.fileSize,
                    modifiedUnixMs: offer.modifiedUnixMs
                )

                var resumeOffset: UInt64 = 0
                var partialHash = FileAcceptPayload.zeroHash
                var primedHasher = SHA256()

                if let existingSize = storage.existingFileSize(at: partialURL),
                   existingSize > 0 && existingSize <= offer.fileSize {
                    setActiveProgress(
                        ActiveTransferProgress(
                            direction: .receiving,
                            currentFileName: cleanRelPath,
                            currentFileIndex: Int(offer.fileIndex) + 1,
                            totalFileCount: Int(rx.batch.fileCount),
                            currentFileBytes: existingSize,
                            currentFileTotalBytes: offer.fileSize,
                            batchBytesTransferred: rx.batchCompletedBytes,
                            batchTotalBytes: rx.batch.totalBytes,
                            speedBytesPerSec: rx.smoothedSpeed,
                            etaSeconds: nil,
                            statusMessage: "Hashing partial file for resume..."
                        )
                    )
                    let computed = try storage.computePrefixSHA256(url: partialURL, length: existingSize)
                    primedHasher = computed.hasher
                    partialHash = computed.digest
                    resumeOffset = existingSize
                    log("Offering resume for \(cleanRelPath) at \(TransferFormatters.bytes(resumeOffset))")
                }

                rx.pendingFile = IncomingFileContext(
                    offer: offer,
                    sanitizedPath: cleanRelPath,
                    partialURL: partialURL,
                    resumeOffset: resumeOffset,
                    hasher: primedHasher
                )

                try await conn.sendFrame(
                    FileAcceptPayload(
                        fileIndex: offer.fileIndex,
                        decision: .accept,
                        resumeOffset: resumeOffset,
                        partialSha256: partialHash
                    ).toFrame()
                )

            case .fileStart:
                guard let rx = activeReceive, let fileCtx = rx.pendingFile else {
                    throw WireError.protocolViolation("FILE_START received without pending FILE_OFFER")
                }
                let start = try FileStartPayload.decode(from: frame.payload)
                guard start.fileIndex == fileCtx.offer.fileIndex else {
                    throw WireError.protocolViolation("FILE_START index mismatch")
                }

                if !FileManager.default.fileExists(atPath: fileCtx.partialURL.path) {
                    FileManager.default.createFile(atPath: fileCtx.partialURL.path, contents: nil)
                }

                let handle = try FileHandle(forUpdating: fileCtx.partialURL)
                if start.startOffset == 0 {
                    try handle.truncate(atOffset: 0)
                    try handle.seek(toOffset: 0)
                    fileCtx.hasher = SHA256()
                    fileCtx.currentOffset = 0
                } else if start.startOffset == fileCtx.resumeOffset {
                    try handle.seek(toOffset: start.startOffset)
                    fileCtx.currentOffset = start.startOffset
                } else {
                    try handle.truncate(atOffset: 0)
                    try handle.seek(toOffset: 0)
                    fileCtx.hasher = SHA256()
                    fileCtx.currentOffset = 0
                }

                fileCtx.handle = handle
                rx.lastWindowTime = CFAbsoluteTimeGetCurrent()
                rx.windowBytes = 0

                setActiveProgress(
                    ActiveTransferProgress(
                        direction: .receiving,
                        currentFileName: fileCtx.sanitizedPath,
                        currentFileIndex: Int(fileCtx.offer.fileIndex) + 1,
                        totalFileCount: Int(rx.batch.fileCount),
                        currentFileBytes: fileCtx.currentOffset,
                        currentFileTotalBytes: fileCtx.offer.fileSize,
                        batchBytesTransferred: rx.batchCompletedBytes + fileCtx.currentOffset,
                        batchTotalBytes: rx.batch.totalBytes,
                        speedBytesPerSec: rx.smoothedSpeed,
                        etaSeconds: nil,
                        statusMessage: "Receiving..."
                    )
                )

            case .fileChunk:
                guard let rx = activeReceive, let fileCtx = rx.pendingFile, let handle = fileCtx.handle else {
                    throw WireError.protocolViolation("FILE_CHUNK received without active FILE_START")
                }
                let chunk = try FileChunkPayload.decode(from: frame.payload)
                guard chunk.fileIndex == fileCtx.offer.fileIndex else {
                    throw WireError.protocolViolation("FILE_CHUNK index mismatch")
                }
                guard chunk.offset == fileCtx.currentOffset else {
                    throw WireError.protocolViolation("FILE_CHUNK offset mismatch: expected \(fileCtx.currentOffset), got \(chunk.offset)")
                }

                try autoreleasepool {
                    try handle.write(contentsOf: chunk.data)
                }
                fileCtx.hasher.update(data: chunk.data)

                let count = UInt64(chunk.data.count)
                fileCtx.currentOffset += count
                rx.sessionWireBytes += count
                rx.windowBytes += count

                let now = CFAbsoluteTimeGetCurrent()
                if now - rx.lastUIUpdateTime >= 0.1 || fileCtx.currentOffset == fileCtx.offer.fileSize {
                    let windowElapsed = max(0.001, now - rx.lastWindowTime)
                    let instantSpeed = Double(rx.windowBytes) / windowElapsed
                    if windowElapsed >= 0.35 {
                        rx.lastWindowTime = now
                        rx.windowBytes = 0
                    }
                    let overallSpeed = Double(rx.sessionWireBytes) / max(0.001, now - rx.startTime)
                    rx.smoothedSpeed = rx.smoothedSpeed == 0 ? instantSpeed : (rx.smoothedSpeed * 0.6 + instantSpeed * 0.4)
                    let effectiveSpeed = rx.smoothedSpeed > 0 ? rx.smoothedSpeed : overallSpeed
                    let transferredNow = rx.batchCompletedBytes + fileCtx.currentOffset
                    let bytesLeft = rx.batch.totalBytes > transferredNow ? (rx.batch.totalBytes - transferredNow) : 0
                    let eta = effectiveSpeed > 1 ? Double(bytesLeft) / effectiveSpeed : nil

                    rx.lastUIUpdateTime = now
                    setActiveProgress(
                        ActiveTransferProgress(
                            direction: .receiving,
                            currentFileName: fileCtx.sanitizedPath,
                            currentFileIndex: Int(fileCtx.offer.fileIndex) + 1,
                            totalFileCount: Int(rx.batch.fileCount),
                            currentFileBytes: fileCtx.currentOffset,
                            currentFileTotalBytes: fileCtx.offer.fileSize,
                            batchBytesTransferred: transferredNow,
                            batchTotalBytes: rx.batch.totalBytes,
                            speedBytesPerSec: effectiveSpeed,
                            etaSeconds: eta,
                            statusMessage: "Receiving \(TransferFormatters.bytes(fileCtx.currentOffset)) / \(TransferFormatters.bytes(fileCtx.offer.fileSize))"
                        )
                    )
                }

            case .fileEnd:
                guard let rx = activeReceive, let fileCtx = rx.pendingFile else {
                    throw WireError.protocolViolation("FILE_END received without active file")
                }
                let endPayload = try FileEndPayload.decode(from: frame.payload)
                rx.closeCurrentFile()

                let computedHash = Data(fileCtx.hasher.finalize())
                if computedHash != endPayload.sha256 {
                    try? FileManager.default.removeItem(at: fileCtx.partialURL)
                    log("SHA-256 mismatch for \(fileCtx.sanitizedPath)!", isError: true)
                    try await conn.sendFrame(FileAckPayload(fileIndex: endPayload.fileIndex, status: .hashMismatch).toFrame())
                    rx.pendingFile = nil
                    continue
                }

                do {
                    let finalURL = try storage.finalizeReceivedFile(
                        partialURL: fileCtx.partialURL,
                        relativePath: fileCtx.sanitizedPath,
                        modifiedUnixMs: fileCtx.offer.modifiedUnixMs
                    )
                    let (isPhoto, isVideo) = storage.classifyMedia(url: finalURL)
                    let record = ReceivedFileRecord(
                        id: UUID(),
                        relativePath: fileCtx.sanitizedPath,
                        localURL: finalURL.standardizedFileURL,
                        fileSize: fileCtx.offer.fileSize,
                        receivedAt: Date(),
                        sha256Hex: TransferFormatters.hexString(computedHash),
                        isPhoto: isPhoto,
                        isVideo: isVideo,
                        savedToPhotos: false
                    )
                    receivedFiles.insert(record, at: 0)
                    rx.batchCompletedBytes += fileCtx.offer.fileSize
                    rx.pendingFile = nil

                    try await conn.sendFrame(FileAckPayload(fileIndex: endPayload.fileIndex, status: .ok).toFrame())
                    log("Received & verified \(fileCtx.sanitizedPath) (\(TransferFormatters.bytes(fileCtx.offer.fileSize)))")
                } catch {
                    log("I/O error finalizing \(fileCtx.sanitizedPath): \(error.localizedDescription)", isError: true)
                    try await conn.sendFrame(FileAckPayload(fileIndex: endPayload.fileIndex, status: .ioError).toFrame())
                    rx.pendingFile = nil
                }

            case .batchEnd:
                let batchEnd = try BatchEndPayload.decode(from: frame.payload)
                if let rx = activeReceive {
                    rx.closeCurrentFile()
                    let elapsed = max(0.001, CFAbsoluteTimeGetCurrent() - rx.startTime)
                    let avgSpeed = Double(rx.sessionWireBytes) / elapsed
                    if batchEnd.status == .completed {
                        log("Incoming batch finished (\(rx.batch.fileCount) item(s), avg \(TransferFormatters.speedMBps(avgSpeed)))")
                    } else {
                        log("Incoming batch ended as cancelled")
                    }
                    activeReceive = nil
                }
                isReceivingBatch = false
                setActiveProgress(nil)
                refreshReceivedFiles()

                if !queuedOutgoingItems.isEmpty && connectionState.isConnected && !isSendingBatch {
                    startSendingQueue()
                }

            case .hello:
                break
            }
        }
    }

    // MARK: - Logging

    private func log(_ message: String, isError: Bool = false) {
        logs.insert(LogEntry(timestamp: Date(), message: message, isError: isError), at: 0)
        if logs.count > 120 {
            logs.removeLast(logs.count - 120)
        }
    }
}

// MARK: - Supporting Helpers

private final class IncomingBatchContext {
    let batch: BatchStartPayload
    let startTime: CFAbsoluteTime = CFAbsoluteTimeGetCurrent()
    var lastWindowTime: CFAbsoluteTime = CFAbsoluteTimeGetCurrent()
    var lastUIUpdateTime: CFAbsoluteTime = 0
    var batchCompletedBytes: UInt64 = 0
    var sessionWireBytes: UInt64 = 0
    var windowBytes: UInt64 = 0
    var smoothedSpeed: Double = 0
    var pendingFile: IncomingFileContext?

    init(batch: BatchStartPayload) {
        self.batch = batch
    }

    func closeCurrentFile() {
        try? pendingFile?.handle?.close()
        pendingFile?.handle = nil
    }
}

private final class IncomingFileContext {
    let offer: FileOfferPayload
    let sanitizedPath: String
    let partialURL: URL
    let resumeOffset: UInt64
    var hasher: SHA256
    var currentOffset: UInt64 = 0
    var handle: FileHandle?

    init(
        offer: FileOfferPayload,
        sanitizedPath: String,
        partialURL: URL,
        resumeOffset: UInt64,
        hasher: SHA256
    ) {
        self.offer = offer
        self.sanitizedPath = sanitizedPath
        self.partialURL = partialURL
        self.resumeOffset = resumeOffset
        self.hasher = hasher
    }
}

private actor ControlMailbox {
    private var queue: [WireFrame] = []
    private var waiter: CheckedContinuation<WireFrame, Error>?
    private var failure: Error?

    func deliver(_ frame: WireFrame) {
        if let waiter {
            self.waiter = nil
            waiter.resume(returning: frame)
        } else {
            queue.append(frame)
        }
    }

    func fail(_ error: Error) {
        failure = error
        if let waiter {
            self.waiter = nil
            waiter.resume(throwing: error)
        }
    }

    func nextFrame() async throws -> WireFrame {
        if !queue.isEmpty {
            return queue.removeFirst()
        }
        if let failure {
            throw failure
        }
        return try await withCheckedThrowingContinuation { continuation in
            self.waiter = continuation
        }
    }
}

private final class CancellationFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var cancelled = false
    private var cancelReason = ""

    var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return cancelled
    }

    var reason: String {
        lock.lock()
        defer { lock.unlock() }
        return cancelReason
    }

    func cancel(reason: String) {
        lock.lock()
        cancelled = true
        cancelReason = reason
        lock.unlock()
    }

    func reset() {
        lock.lock()
        cancelled = false
        cancelReason = ""
        lock.unlock()
    }
}