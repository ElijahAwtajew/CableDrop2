import Foundation

enum ConnectionState: Equatable {
    case starting
    case listening
    case connected(peerName: String, platform: PlatformType)
    case error(String)

    var isConnected: Bool {
        if case .connected = self { return true }
        return false
    }
}

enum TransferDirection: String, Sendable {
    case sending = "Sending to PC"
    case receiving = "Receiving from PC"
}

struct OutgoingFileItem: Identifiable, Sendable {
    let id: UUID
    let sourceURL: URL
    let relativePath: String
    let fileSize: UInt64
    let modifiedUnixMs: Int64
    let isDirectory: Bool
    let isTemporaryStagingFile: Bool
    let securityScopedRootURL: URL?

    init(
        id: UUID = UUID(),
        sourceURL: URL,
        relativePath: String,
        fileSize: UInt64,
        modifiedUnixMs: Int64,
        isDirectory: Bool,
        isTemporaryStagingFile: Bool = false,
        securityScopedRootURL: URL? = nil
    ) {
        self.id = id
        self.sourceURL = sourceURL
        self.relativePath = relativePath
        self.fileSize = fileSize
        self.modifiedUnixMs = modifiedUnixMs
        self.isDirectory = isDirectory
        self.isTemporaryStagingFile = isTemporaryStagingFile
        self.securityScopedRootURL = securityScopedRootURL
    }
}

struct ReceivedFileRecord: Identifiable, Hashable, Sendable {
    let id: UUID
    let relativePath: String
    let localURL: URL
    let fileSize: UInt64
    let receivedAt: Date
    let sha256Hex: String?
    let isPhoto: Bool
    let isVideo: Bool
    var savedToPhotos: Bool

    var isMedia: Bool {
        isPhoto || isVideo
    }

    var fileName: String {
        localURL.lastPathComponent
    }
}

struct ActiveTransferProgress: Sendable {
    var direction: TransferDirection
    var currentFileName: String
    var currentFileIndex: Int
    var totalFileCount: Int
    var currentFileBytes: UInt64
    var currentFileTotalBytes: UInt64
    var batchBytesTransferred: UInt64
    var batchTotalBytes: UInt64
    var speedBytesPerSec: Double
    var etaSeconds: Double?
    var statusMessage: String

    var currentFileFraction: Double {
        guard currentFileTotalBytes > 0 else { return 1.0 }
        return min(1.0, Double(currentFileBytes) / Double(currentFileTotalBytes))
    }

    var batchFraction: Double {
        guard batchTotalBytes > 0 else { return totalFileCount > 0 ? Double(currentFileIndex) / Double(totalFileCount) : 0 }
        return min(1.0, Double(batchBytesTransferred) / Double(batchTotalBytes))
    }
}

struct LogEntry: Identifiable, Sendable {
    let id = UUID()
    let timestamp: Date
    let message: String
    let isError: Bool
}

enum TransferFormatters {
    static func bytes(_ count: UInt64) -> String {
        let formatter = ByteCountFormatter()
        formatter.allowedUnits = [.useBytes, .useKB, .useMB, .useGB, .useTB]
        formatter.countStyle = .file
        return formatter.string(fromByteCount: Int64(min(count, UInt64(Int64.max))))
    }

    static func speedMBps(_ bytesPerSec: Double) -> String {
        let mbps = bytesPerSec / (1024.0 * 1024.0)
        if mbps >= 100 {
            return String(format: "%.0f MB/s", mbps)
        } else if mbps >= 10 {
            return String(format: "%.1f MB/s", mbps)
        } else {
            return String(format: "%.2f MB/s", mbps)
        }
    }

    static func eta(_ seconds: Double?) -> String {
        guard let seconds, seconds.isFinite, seconds >= 0 else {
            return "--:--"
        }
        let total = Int(seconds.rounded())
        let hours = total / 3600
        let minutes = (total % 3600) / 60
        let secs = total % 60
        if hours > 0 {
            return String(format: "%d:%02d:%02d", hours, minutes, secs)
        }
        return String(format: "%02d:%02d", minutes, secs)
    }

    static func hexString(_ data: Data) -> String {
        data.map { String(format: "%02x", $0) }.joined()
    }
}