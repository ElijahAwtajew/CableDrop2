import Foundation
import Network

final class FramedConnection: @unchecked Sendable {
    let id = UUID()
    private let connection: NWConnection
    private let queue: DispatchQueue

    // Internal O(1) cursor buffer accessed sequentially by the single read loop.
    private var readBuffer = Data()
    private var readOffset: Int = 0

    // Serializes concurrent frame writes (e.g. PONG/CANCEL while streaming).
    private let sendActor = SendSerializer()

    init(connection: NWConnection, queue: DispatchQueue) {
        self.connection = connection
        self.queue = queue
        self.readBuffer.reserveCapacity(WireProtocol.socketBufferSize)
    }

    func start(onStateUpdate: @escaping @Sendable (NWConnection.State) -> Void) {
        connection.stateUpdateHandler = onStateUpdate
        connection.start(queue: queue)
    }

    func cancel() {
        connection.cancel()
    }

    func sendFrame(_ frame: WireFrame) async throws {
        let raw = frame.encode()
        try await sendActor.enqueue { [connection] in
            try await Self.writeAll(raw, on: connection)
        }
    }

    func readFrame() async throws -> WireFrame {
        let header = try await readExact(WireProtocol.headerSize)
        let (frameType, payloadLength) = try WireFrame.decodeHeader(header)
        let payload: Data
        if payloadLength > 0 {
            payload = try await readExact(Int(payloadLength))
        } else {
            payload = Data()
        }
        return WireFrame(type: frameType, payload: payload)
    }

    private func readExact(_ count: Int) async throws -> Data {
        while availableBytes < count {
            let chunk = try await receiveChunk()
            if chunk.isEmpty {
                throw WireError.connectionClosed
            }
            if readOffset > 0 && readOffset == readBuffer.count {
                readBuffer.removeAll(keepingCapacity: true)
                readOffset = 0
            }
            readBuffer.append(chunk)
        }

        let result = readBuffer.withUnsafeBytes { ptr in
            Data(bytes: ptr.baseAddress!.advanced(by: readOffset), count: count)
        }
        readOffset += count

        if readOffset == readBuffer.count {
            readBuffer.removeAll(keepingCapacity: true)
            readOffset = 0
        } else if readOffset >= WireProtocol.socketBufferSize {
            readBuffer = Data(readBuffer[readOffset...])
            readOffset = 0
        }

        return result
    }

    private var availableBytes: Int {
        readBuffer.count - readOffset
    }

    private func receiveChunk() async throws -> Data {
        try await withCheckedThrowingContinuation { continuation in
            let guardBox = ContinuationGuard()
            connection.receive(
                minimumIncompleteLength: 1,
                maximumLength: WireProtocol.socketBufferSize
            ) { content, _, isComplete, error in
                guard guardBox.tryClaim() else { return }
                if let error {
                    continuation.resume(throwing: error)
                } else if let content, !content.isEmpty {
                    continuation.resume(returning: content)
                } else if isComplete {
                    continuation.resume(throwing: WireError.connectionClosed)
                } else {
                    continuation.resume(throwing: WireError.connectionClosed)
                }
            }
        }
    }

    private static func writeAll(_ data: Data, on connection: NWConnection) async throws {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            let guardBox = ContinuationGuard()
            connection.send(
                content: data,
                completion: .contentProcessed { error in
                    guard guardBox.tryClaim() else { return }
                    if let error {
                        continuation.resume(throwing: error)
                    } else {
                        continuation.resume(returning: ())
                    }
                }
            )
        }
    }
}

private final class ContinuationGuard: @unchecked Sendable {
    private let lock = NSLock()
    private var claimed = false

    func tryClaim() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if claimed { return false }
        claimed = true
        return true
    }
}

private actor SendSerializer {
    private var tail: Task<Void, Never>?

    func enqueue(_ operation: @escaping @Sendable () async throws -> Void) async throws {
        let previous = tail
        let current = Task<Void, Error> {
            await previous?.value
            try await operation()
        }
        tail = Task<Void, Never> {
            _ = try? await current.value
        }
        try await current.value
    }
}