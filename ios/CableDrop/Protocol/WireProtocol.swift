import Foundation

enum WireProtocol {
    static let magic: UInt32 = 0x43445250 // "CDRP"
    static let version: UInt16 = 1
    static let usbPort: UInt16 = 23456
    static let headerSize: Int = 9
    static let defaultChunkSize: Int = 2 * 1024 * 1024 // 2 MB
    static let maxChunkSize: Int = 4 * 1024 * 1024     // 4 MB
    static let socketBufferSize: Int = 4 * 1024 * 1024 // 4 MB
    static let maxPayloadLength: UInt32 = UInt32(maxChunkSize + 64)
}

enum WireError: LocalizedError {
    case invalidMagic(UInt32)
    case unknownFrameType(UInt8)
    case payloadTooLarge(UInt32)
    case truncatedPayload
    case invalidUTF8
    case unsupportedVersion(UInt16)
    case unexpectedFrame(expected: String, actual: FrameType)
    case protocolViolation(String)
    case remoteCancelled(String)
    case connectionClosed

    var errorDescription: String? {
        switch self {
        case .invalidMagic(let value):
            return String(format: "Invalid frame magic: 0x%08X", value)
        case .unknownFrameType(let raw):
            return String(format: "Unknown frame type: 0x%02X", raw)
        case .payloadTooLarge(let length):
            return "Payload exceeds limit: \(length) bytes"
        case .truncatedPayload:
            return "Truncated binary frame payload"
        case .invalidUTF8:
            return "Invalid UTF-8 string in binary frame"
        case .unsupportedVersion(let version):
            return "Unsupported protocol version: \(version)"
        case .unexpectedFrame(let expected, let actual):
            return "Unexpected frame \(actual) (expected \(expected))"
        case .protocolViolation(let detail):
            return "Protocol error: \(detail)"
        case .remoteCancelled(let reason):
            return reason.isEmpty ? "Transfer cancelled by peer" : "Peer cancelled: \(reason)"
        case .connectionClosed:
            return "USB connection closed"
        }
    }
}

enum FrameType: UInt8, CustomStringConvertible, Sendable {
    case hello = 0x01
    case batchStart = 0x02
    case batchAck = 0x03
    case fileOffer = 0x04
    case fileAccept = 0x05
    case fileStart = 0x06
    case fileChunk = 0x07
    case fileEnd = 0x08
    case fileAck = 0x09
    case batchEnd = 0x0A
    case cancel = 0x0B
    case ping = 0x0C
    case pong = 0x0D

    var description: String {
        switch self {
        case .hello: return "HELLO"
        case .batchStart: return "BATCH_START"
        case .batchAck: return "BATCH_ACK"
        case .fileOffer: return "FILE_OFFER"
        case .fileAccept: return "FILE_ACCEPT"
        case .fileStart: return "FILE_START"
        case .fileChunk: return "FILE_CHUNK"
        case .fileEnd: return "FILE_END"
        case .fileAck: return "FILE_ACK"
        case .batchEnd: return "BATCH_END"
        case .cancel: return "CANCEL"
        case .ping: return "PING"
        case .pong: return "PONG"
        }
    }
}

enum PlatformType: UInt8, Sendable {
    case iOS = 0x01
    case windows = 0x02

    var displayName: String {
        switch self {
        case .iOS: return "iPhone"
        case .windows: return "Windows PC"
        }
    }
}

enum BatchAckStatus: UInt8, Sendable {
    case accepted = 0x00
    case busy = 0x01
}

enum FileDecision: UInt8, Sendable {
    case accept = 0x00
    case skip = 0x01
    case reject = 0x02
}

enum FileAckStatus: UInt8, Sendable {
    case ok = 0x00
    case hashMismatch = 0x01
    case ioError = 0x02
}

enum BatchEndStatus: UInt8, Sendable {
    case completed = 0x00
    case cancelled = 0x01
}

struct WireFrame: Sendable {
    let type: FrameType
    let payload: Data

    func encode() -> Data {
        var writer = BinaryWriter(capacity: WireProtocol.headerSize + payload.count)
        writer.writeUInt32(WireProtocol.magic)
        writer.writeUInt8(type.rawValue)
        writer.writeUInt32(UInt32(payload.count))
        writer.writeData(payload)
        return writer.data
    }

    static func decodeHeader(_ header: Data) throws -> (FrameType, UInt32) {
        var reader = BinaryReader(data: header)
        let magic = try reader.readUInt32()
        guard magic == WireProtocol.magic else {
            throw WireError.invalidMagic(magic)
        }
        let rawType = try reader.readUInt8()
        guard let type = FrameType(rawValue: rawType) else {
            throw WireError.unknownFrameType(rawType)
        }
        let length = try reader.readUInt32()
        guard length <= WireProtocol.maxPayloadLength else {
            throw WireError.payloadTooLarge(length)
        }
        return (type, length)
    }
}

// MARK: - Big-Endian Binary Writer / Reader

struct BinaryWriter {
    private(set) var data: Data

    init(capacity: Int = 64) {
        self.data = Data()
        self.data.reserveCapacity(capacity)
    }

    mutating func writeUInt8(_ value: UInt8) {
        data.append(value)
    }

    mutating func writeUInt16(_ value: UInt16) {
        var be = value.bigEndian
        withUnsafeBytes(of: &be) { data.append(contentsOf: $0) }
    }

    mutating func writeUInt32(_ value: UInt32) {
        var be = value.bigEndian
        withUnsafeBytes(of: &be) { data.append(contentsOf: $0) }
    }

    mutating func writeUInt64(_ value: UInt64) {
        var be = value.bigEndian
        withUnsafeBytes(of: &be) { data.append(contentsOf: $0) }
    }

    mutating func writeInt64(_ value: Int64) {
        writeUInt64(UInt64(bitPattern: value))
    }

    mutating func writeData(_ bytes: Data) {
        data.append(bytes)
    }

    mutating func writeUUID(_ uuid: UUID) {
        var raw = uuid.uuid
        withUnsafeBytes(of: &raw) { data.append(contentsOf: $0) }
    }

    mutating func writeStringUInt16(_ string: String) {
        let utf8 = Data(string.utf8)
        let clampedCount = min(utf8.count, Int(UInt16.max))
        writeUInt16(UInt16(clampedCount))
        data.append(utf8.prefix(clampedCount))
    }
}

struct BinaryReader {
    private let data: Data
    private var offset: Int = 0

    init(data: Data) {
        self.data = data
    }

    var remainingCount: Int {
        data.count - offset
    }

    mutating func readUInt8() throws -> UInt8 {
        guard offset + 1 <= data.count else { throw WireError.truncatedPayload }
        let value = data.withUnsafeBytes { ptr in
            ptr.loadUnaligned(fromByteOffset: offset, as: UInt8.self)
        }
        offset += 1
        return value
    }

    mutating func readUInt16() throws -> UInt16 {
        guard offset + 2 <= data.count else { throw WireError.truncatedPayload }
        let raw = data.withUnsafeBytes { ptr in
            ptr.loadUnaligned(fromByteOffset: offset, as: UInt16.self)
        }
        offset += 2
        return UInt16(bigEndian: raw)
    }

    mutating func readUInt32() throws -> UInt32 {
        guard offset + 4 <= data.count else { throw WireError.truncatedPayload }
        let raw = data.withUnsafeBytes { ptr in
            ptr.loadUnaligned(fromByteOffset: offset, as: UInt32.self)
        }
        offset += 4
        return UInt32(bigEndian: raw)
    }

    mutating func readUInt64() throws -> UInt64 {
        guard offset + 8 <= data.count else { throw WireError.truncatedPayload }
        let raw = data.withUnsafeBytes { ptr in
            ptr.loadUnaligned(fromByteOffset: offset, as: UInt64.self)
        }
        offset += 8
        return UInt64(bigEndian: raw)
    }

    mutating func readInt64() throws -> Int64 {
        Int64(bitPattern: try readUInt64())
    }

    mutating func readBytes(_ count: Int) throws -> Data {
        guard count >= 0, offset + count <= data.count else { throw WireError.truncatedPayload }
        let result = data.withUnsafeBytes { ptr in
            Data(bytes: ptr.baseAddress!.advanced(by: offset), count: count)
        }
        offset += count
        return result
    }

    mutating func readRemainingBytes() -> Data {
        guard offset < data.count else { return Data() }
        let count = data.count - offset
        let result = data.withUnsafeBytes { ptr in
            Data(bytes: ptr.baseAddress!.advanced(by: offset), count: count)
        }
        offset = data.count
        return result
    }

    mutating func readUUID() throws -> UUID {
        let bytes = try readBytes(16)
        let tuple: uuid_t = bytes.withUnsafeBytes { ptr in
            ptr.loadUnaligned(as: uuid_t.self)
        }
        return UUID(uuid: tuple)
    }

    mutating func readStringUInt16() throws -> String {
        let length = Int(try readUInt16())
        let bytes = try readBytes(length)
        guard let str = String(data: bytes, encoding: .utf8) else {
            throw WireError.invalidUTF8
        }
        return str
    }
}

// MARK: - Typed Frame Payloads

struct HelloPayload: Sendable {
    let version: UInt16
    let platform: PlatformType
    let deviceName: String

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 5 + deviceName.utf8.count)
        writer.writeUInt16(version)
        writer.writeUInt8(platform.rawValue)
        writer.writeStringUInt16(deviceName)
        return WireFrame(type: .hello, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> HelloPayload {
        var reader = BinaryReader(data: payload)
        let version = try reader.readUInt16()
        let rawPlatform = try reader.readUInt8()
        let platform = PlatformType(rawValue: rawPlatform) ?? .windows
        let name = try reader.readStringUInt16()
        return HelloPayload(version: version, platform: platform, deviceName: name)
    }
}

struct BatchStartPayload: Sendable {
    let batchId: UUID
    let fileCount: UInt32
    let totalBytes: UInt64

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 28)
        writer.writeUUID(batchId)
        writer.writeUInt32(fileCount)
        writer.writeUInt64(totalBytes)
        return WireFrame(type: .batchStart, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> BatchStartPayload {
        var reader = BinaryReader(data: payload)
        return BatchStartPayload(
            batchId: try reader.readUUID(),
            fileCount: try reader.readUInt32(),
            totalBytes: try reader.readUInt64()
        )
    }
}

struct BatchAckPayload: Sendable {
    let batchId: UUID
    let status: BatchAckStatus

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 17)
        writer.writeUUID(batchId)
        writer.writeUInt8(status.rawValue)
        return WireFrame(type: .batchAck, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> BatchAckPayload {
        var reader = BinaryReader(data: payload)
        let batchId = try reader.readUUID()
        let rawStatus = try reader.readUInt8()
        guard let status = BatchAckStatus(rawValue: rawStatus) else {
            throw WireError.protocolViolation("Invalid BATCH_ACK status \(rawStatus)")
        }
        return BatchAckPayload(batchId: batchId, status: status)
    }
}

struct FileOfferPayload: Sendable {
    let fileIndex: UInt32
    let fileSize: UInt64
    let modifiedUnixMs: Int64
    let isDirectory: Bool
    let relativePath: String

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 23 + relativePath.utf8.count)
        writer.writeUInt32(fileIndex)
        writer.writeUInt64(fileSize)
        writer.writeInt64(modifiedUnixMs)
        writer.writeUInt8(isDirectory ? 1 : 0)
        writer.writeStringUInt16(relativePath)
        return WireFrame(type: .fileOffer, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> FileOfferPayload {
        var reader = BinaryReader(data: payload)
        return FileOfferPayload(
            fileIndex: try reader.readUInt32(),
            fileSize: try reader.readUInt64(),
            modifiedUnixMs: try reader.readInt64(),
            isDirectory: (try reader.readUInt8()) != 0,
            relativePath: try reader.readStringUInt16()
        )
    }
}

struct FileAcceptPayload: Sendable {
    let fileIndex: UInt32
    let decision: FileDecision
    let resumeOffset: UInt64
    let partialSha256: Data // Always 32 bytes

    static let zeroHash = Data(repeating: 0, count: 32)

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 45)
        writer.writeUInt32(fileIndex)
        writer.writeUInt8(decision.rawValue)
        writer.writeUInt64(resumeOffset)
        let hashBytes = partialSha256.count == 32 ? partialSha256 : Self.zeroHash
        writer.writeData(hashBytes)
        return WireFrame(type: .fileAccept, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> FileAcceptPayload {
        var reader = BinaryReader(data: payload)
        let index = try reader.readUInt32()
        let rawDecision = try reader.readUInt8()
        guard let decision = FileDecision(rawValue: rawDecision) else {
            throw WireError.protocolViolation("Invalid FILE_ACCEPT decision \(rawDecision)")
        }
        let resumeOffset = try reader.readUInt64()
        let hash = try reader.readBytes(32)
        return FileAcceptPayload(
            fileIndex: index,
            decision: decision,
            resumeOffset: resumeOffset,
            partialSha256: hash
        )
    }
}

struct FileStartPayload: Sendable {
    let fileIndex: UInt32
    let startOffset: UInt64

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 12)
        writer.writeUInt32(fileIndex)
        writer.writeUInt64(startOffset)
        return WireFrame(type: .fileStart, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> FileStartPayload {
        var reader = BinaryReader(data: payload)
        return FileStartPayload(
            fileIndex: try reader.readUInt32(),
            startOffset: try reader.readUInt64()
        )
    }
}

struct FileChunkPayload: Sendable {
    let fileIndex: UInt32
    let offset: UInt64
    let data: Data

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 12 + data.count)
        writer.writeUInt32(fileIndex)
        writer.writeUInt64(offset)
        writer.writeData(data)
        return WireFrame(type: .fileChunk, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> FileChunkPayload {
        var reader = BinaryReader(data: payload)
        let index = try reader.readUInt32()
        let offset = try reader.readUInt64()
        let chunkData = reader.readRemainingBytes()
        return FileChunkPayload(fileIndex: index, offset: offset, data: chunkData)
    }
}

struct FileEndPayload: Sendable {
    let fileIndex: UInt32
    let sha256: Data // Always 32 bytes

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 36)
        writer.writeUInt32(fileIndex)
        writer.writeData(sha256)
        return WireFrame(type: .fileEnd, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> FileEndPayload {
        var reader = BinaryReader(data: payload)
        return FileEndPayload(
            fileIndex: try reader.readUInt32(),
            sha256: try reader.readBytes(32)
        )
    }
}

struct FileAckPayload: Sendable {
    let fileIndex: UInt32
    let status: FileAckStatus

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 5)
        writer.writeUInt32(fileIndex)
        writer.writeUInt8(status.rawValue)
        return WireFrame(type: .fileAck, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> FileAckPayload {
        var reader = BinaryReader(data: payload)
        let index = try reader.readUInt32()
        let rawStatus = try reader.readUInt8()
        guard let status = FileAckStatus(rawValue: rawStatus) else {
            throw WireError.protocolViolation("Invalid FILE_ACK status \(rawStatus)")
        }
        return FileAckPayload(fileIndex: index, status: status)
    }
}

struct BatchEndPayload: Sendable {
    let batchId: UUID
    let status: BatchEndStatus

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 17)
        writer.writeUUID(batchId)
        writer.writeUInt8(status.rawValue)
        return WireFrame(type: .batchEnd, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> BatchEndPayload {
        var reader = BinaryReader(data: payload)
        let batchId = try reader.readUUID()
        let rawStatus = try reader.readUInt8()
        guard let status = BatchEndStatus(rawValue: rawStatus) else {
            throw WireError.protocolViolation("Invalid BATCH_END status \(rawStatus)")
        }
        return BatchEndPayload(batchId: batchId, status: status)
    }
}

struct CancelPayload: Sendable {
    let reason: String

    func toFrame() -> WireFrame {
        var writer = BinaryWriter(capacity: 2 + reason.utf8.count)
        writer.writeStringUInt16(reason)
        return WireFrame(type: .cancel, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> CancelPayload {
        var reader = BinaryReader(data: payload)
        return CancelPayload(reason: try reader.readStringUInt16())
    }
}

struct PingPongPayload: Sendable {
    let timestampMs: Int64

    func toFrame(type: FrameType) -> WireFrame {
        var writer = BinaryWriter(capacity: 8)
        writer.writeInt64(timestampMs)
        return WireFrame(type: type, payload: writer.data)
    }

    static func decode(from payload: Data) throws -> PingPongPayload {
        var reader = BinaryReader(data: payload)
        return PingPongPayload(timestampMs: try reader.readInt64())
    }
}