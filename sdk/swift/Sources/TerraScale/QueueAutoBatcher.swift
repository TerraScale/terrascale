import Foundation

let terraScaleDefaultQueueBatchInFlight = 16
let terraScaleMaxAutoBatchBytes = 1_900_000
private let batchPrefix = Data("{\"messages\":[".utf8)
private let batchSuffix = Data("]}".utf8)

struct BatchCredential: Sendable, Hashable {
    let revision: UInt64
    let token: String?
    let fromProvider: Bool
}

private struct LaneKey: Hashable, Sendable {
    let queuePath: String
    let isAck: Bool
    let idempotent: Bool
    let revision: UInt64
    let token: String?
    let fromProvider: Bool
    let headersKey: String
}

private func clientClosedError() -> TerraScaleError {
    TerraScaleError(kind: .aborted, code: "aborted", message: "Client was closed.")
}

private func leaseLostError() -> TerraScaleError {
    TerraScaleError(
        kind: .http,
        code: terraScaleQueueCodeLeaseLost,
        message: "The message lease is no longer active.",
        status: 409,
        retryable: false,
        outcomeUnknown: false
    )
}

private final class SendWaiter: @unchecked Sendable {
    private let lock = NSLock()
    let payloadBytes: Data
    private var cancelledFlag = false
    private var resumedFlag = false
    private var continuation: CheckedContinuation<QueueSent, Error>?

    init(payloadBytes: Data) {
        self.payloadBytes = payloadBytes
    }

    var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return cancelledFlag
    }

    func attach(_ continuation: CheckedContinuation<QueueSent, Error>) {
        var failNow = false
        lock.lock()
        if cancelledFlag && !resumedFlag {
            resumedFlag = true
            failNow = true
        } else {
            self.continuation = continuation
        }
        lock.unlock()
        if failNow {
            continuation.resume(throwing: TerraScaleError(kind: .aborted, code: "aborted", message: "Request was cancelled."))
        }
    }

    func succeed(_ value: QueueSent) {
        let cont: CheckedContinuation<QueueSent, Error>?
        lock.lock()
        if resumedFlag {
            cont = nil
        } else {
            resumedFlag = true
            cont = continuation
            continuation = nil
        }
        lock.unlock()
        cont?.resume(returning: value)
    }

    func fail(_ error: Error) {
        let cont: CheckedContinuation<QueueSent, Error>?
        lock.lock()
        if resumedFlag {
            cont = nil
        } else {
            resumedFlag = true
            cont = continuation
            continuation = nil
        }
        lock.unlock()
        cont?.resume(throwing: error)
    }

    func cancel() {
        let cont: CheckedContinuation<QueueSent, Error>?
        lock.lock()
        cancelledFlag = true
        if resumedFlag || continuation == nil {
            cont = nil
        } else {
            resumedFlag = true
            cont = continuation
            continuation = nil
        }
        lock.unlock()
        cont?.resume(throwing: TerraScaleError(kind: .aborted, code: "aborted", message: "Request was cancelled."))
    }
}

private final class AckWaiter: @unchecked Sendable {
    private let lock = NSLock()
    let id: String
    let lease: String
    let payloadBytes: Data
    private var cancelledFlag = false
    private var resumedFlag = false
    private var continuation: CheckedContinuation<QueueMutation, Error>?

    init(id: String, lease: String, payloadBytes: Data) {
        self.id = id
        self.lease = lease
        self.payloadBytes = payloadBytes
    }

    var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return cancelledFlag
    }

    func attach(_ continuation: CheckedContinuation<QueueMutation, Error>) {
        var failNow = false
        lock.lock()
        if cancelledFlag && !resumedFlag {
            resumedFlag = true
            failNow = true
        } else {
            self.continuation = continuation
        }
        lock.unlock()
        if failNow {
            continuation.resume(throwing: TerraScaleError(kind: .aborted, code: "aborted", message: "Request was cancelled."))
        }
    }

    func succeed(_ value: QueueMutation) {
        let cont: CheckedContinuation<QueueMutation, Error>?
        lock.lock()
        if resumedFlag {
            cont = nil
        } else {
            resumedFlag = true
            cont = continuation
            continuation = nil
        }
        lock.unlock()
        cont?.resume(returning: value)
    }

    func fail(_ error: Error) {
        let cont: CheckedContinuation<QueueMutation, Error>?
        lock.lock()
        if resumedFlag {
            cont = nil
        } else {
            resumedFlag = true
            cont = continuation
            continuation = nil
        }
        lock.unlock()
        cont?.resume(throwing: error)
    }

    func cancel() {
        let cont: CheckedContinuation<QueueMutation, Error>?
        lock.lock()
        cancelledFlag = true
        if resumedFlag || continuation == nil {
            cont = nil
        } else {
            resumedFlag = true
            cont = continuation
            continuation = nil
        }
        lock.unlock()
        cont?.resume(throwing: TerraScaleError(kind: .aborted, code: "aborted", message: "Request was cancelled."))
    }
}

private enum PendingEntry: Sendable {
    case send(SendWaiter)
    case ack(AckWaiter)

    var byteLength: Int {
        switch self {
        case let .send(w): return w.payloadBytes.count
        case let .ack(w): return w.payloadBytes.count
        }
    }

    var payloadBytes: Data {
        switch self {
        case let .send(w): return w.payloadBytes
        case let .ack(w): return w.payloadBytes
        }
    }

    var isCancelled: Bool {
        switch self {
        case let .send(w): return w.isCancelled
        case let .ack(w): return w.isCancelled
        }
    }

    var ackId: String? {
        switch self {
        case .send: return nil
        case let .ack(w): return w.id
        }
    }

    func fail(_ error: Error) {
        switch self {
        case let .send(w): w.fail(error)
        case let .ack(w): w.fail(error)
        }
    }

    func cancel() {
        switch self {
        case let .send(w): w.cancel()
        case let .ack(w): w.cancel()
        }
    }
}

private final class BatchLane {
    let key: LaneKey
    let transport: TerraScaleTransport
    var pending: [PendingEntry] = []
    var pendingStart = 0
    var inFlight = 0

    init(key: LaneKey, transport: TerraScaleTransport) {
        self.key = key
        self.transport = transport
    }

    var pendingCount: Int { pending.count - pendingStart }

    var firstPending: PendingEntry { pending[pendingStart] }

    func removeFirst() -> PendingEntry {
        let item = pending[pendingStart]
        pendingStart += 1
        if pendingStart == pending.count {
            pending.removeAll(keepingCapacity: true)
            pendingStart = 0
        } else if pendingStart > 64 && pendingStart * 2 >= pending.count {
            pending.removeFirst(pendingStart)
            pendingStart = 0
        }
        return item
    }

    func prepend(_ items: [PendingEntry]) {
        if items.isEmpty { return }
        var combined = items
        if pendingStart < pending.count {
            combined.append(contentsOf: pending[pendingStart...])
        }
        pending = combined
        pendingStart = 0
    }

    func drainPending(into out: inout [PendingEntry]) {
        if pendingStart < pending.count {
            out.append(contentsOf: pending[pendingStart...])
        }
        pending.removeAll(keepingCapacity: false)
        pendingStart = 0
    }
}

final class QueueAutoBatcherRegistry: @unchecked Sendable {
    private let state = QueueStateLock()
    private let maxInFlight: Int
    private var lanes: [LaneKey: BatchLane] = [:]
    private var closed = false

    init(maxInFlight: Int = terraScaleDefaultQueueBatchInFlight) {
        self.maxInFlight = maxInFlight
    }

    func close() {
        let drained: [PendingEntry] = state.run {
            if closed { return [] }
            closed = true
            var drained: [PendingEntry] = []
            for (key, lane) in lanes {
                lane.drainPending(into: &drained)
                if lane.inFlight == 0 {
                    lanes.removeValue(forKey: key)
                }
            }
            return drained
        }
        let error = clientClosedError()
        for entry in drained {
            entry.fail(error)
        }
    }

    func enqueueSend(
        transport: TerraScaleTransport,
        queuePath: String,
        payloadBytes: Data,
        idempotent: Bool,
        credential: BatchCredential
    ) async throws -> QueueSent {
        let key = LaneKey(
            queuePath: queuePath,
            isAck: false,
            idempotent: idempotent,
            revision: credential.revision,
            token: credential.token,
            fromProvider: credential.fromProvider,
            headersKey: transport.headersKey
        )
        if tryAcquireDirectSlot(key: key, transport: transport) {
            do {
                let sent: QueueSent = try await transport.sendJSON(
                    method: "POST",
                    path: "\(queuePath)/send",
                    bodyData: payloadBytes,
                    idempotent: idempotent,
                    options: nil,
                    expectedRevision: key.revision,
                    as: QueueSent.self
                )
                finishSlot(key: key)
                return sent
            } catch {
                finishSlot(key: key)
                throw error
            }
        }
        if state.run({ closed }) {
            throw clientClosedError()
        }
        let waiter = SendWaiter(payloadBytes: payloadBytes)
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                waiter.attach(continuation)
                if !waiter.isCancelled {
                    enqueueEntry(key: key, transport: transport, entry: .send(waiter))
                }
            }
        } onCancel: {
            waiter.cancel()
        }
    }

    func enqueueAck(
        transport: TerraScaleTransport,
        queuePath: String,
        id: String,
        lease: String,
        payloadBytes: Data,
        credential: BatchCredential
    ) async throws -> QueueMutation {
        let key = LaneKey(
            queuePath: queuePath,
            isAck: true,
            idempotent: false,
            revision: credential.revision,
            token: credential.token,
            fromProvider: credential.fromProvider,
            headersKey: transport.headersKey
        )
        if tryAcquireDirectSlot(key: key, transport: transport) {
            do {
                let mutation: QueueMutation = try await transport.sendJSON(
                    method: "POST",
                    path: "\(queuePath)/ack",
                    bodyData: payloadBytes,
                    idempotent: false,
                    options: nil,
                    expectedRevision: key.revision,
                    as: QueueMutation.self
                )
                finishSlot(key: key)
                return mutation
            } catch {
                finishSlot(key: key)
                throw error
            }
        }
        if state.run({ closed }) {
            throw clientClosedError()
        }
        let waiter = AckWaiter(id: id, lease: lease, payloadBytes: payloadBytes)
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                waiter.attach(continuation)
                if !waiter.isCancelled {
                    enqueueEntry(key: key, transport: transport, entry: .ack(waiter))
                }
            }
        } onCancel: {
            waiter.cancel()
        }
    }

    private func tryAcquireDirectSlot(key: LaneKey, transport: TerraScaleTransport) -> Bool {
        state.run {
            if closed {
                return false
            }
            if let lane = lanes[key] {
                if lane.inFlight < maxInFlight && lane.pendingCount == 0 {
                    lane.inFlight += 1
                    return true
                }
                return false
            }
            let lane = BatchLane(key: key, transport: transport)
            lane.inFlight = 1
            lanes[key] = lane
            return true
        }
    }

    private func enqueueEntry(key: LaneKey, transport: TerraScaleTransport, entry: PendingEntry) {
        var refused = false
        let batch: [PendingEntry]? = state.run {
            if closed {
                refused = true
                return nil
            }
            let lane: BatchLane
            if let existing = lanes[key] {
                lane = existing
            } else {
                lane = BatchLane(key: key, transport: transport)
                lanes[key] = lane
            }
            lane.pending.append(entry)
            guard lane.inFlight < maxInFlight, let batch = popBatch(lane) else {
                return nil
            }
            lane.inFlight += 1
            return batch
        }
        if refused {
            entry.fail(clientClosedError())
        } else if let batch {
            spawnBatch(key: key, transport: transport, items: batch)
        }
    }

    private func finishSlot(key: LaneKey) {
        let next: (TerraScaleTransport, [PendingEntry])? = state.run {
            guard let lane = lanes[key] else { return nil }
            lane.inFlight -= 1
            if !closed, let batch = popBatch(lane) {
                lane.inFlight += 1
                return (lane.transport, batch)
            }
            if lane.inFlight == 0 && lane.pendingCount == 0 {
                lanes.removeValue(forKey: key)
            }
            return nil
        }
        if let (transport, batch) = next {
            spawnBatch(key: key, transport: transport, items: batch)
        }
    }

    private func popBatch(_ lane: BatchLane) -> [PendingEntry]? {
        while lane.pendingCount > 0 && lane.firstPending.isCancelled {
            _ = lane.removeFirst()
        }
        if lane.pendingCount == 0 {
            return nil
        }
        let first = lane.firstPending
        if first.byteLength > terraScaleMaxAutoBatchBytes {
            return [lane.removeFirst()]
        }
        var batch: [PendingEntry] = []
        batch.reserveCapacity(min(lane.pendingCount, terraScaleMaxQueueBatch))
        var totalBytes = batchPrefix.count + batchSuffix.count
        var seenAckIds: Set<String> = lane.key.isAck ? Set<String>() : []
        var deferredDupes: [PendingEntry] = []
        while lane.pendingCount > 0 && batch.count < terraScaleMaxQueueBatch {
            let head = lane.firstPending
            if head.isCancelled {
                _ = lane.removeFirst()
                continue
            }
            if !batch.isEmpty && head.byteLength > terraScaleMaxAutoBatchBytes {
                break
            }
            let added = head.byteLength + (batch.isEmpty ? 0 : 1)
            if !batch.isEmpty && totalBytes + added > terraScaleMaxAutoBatchBytes {
                break
            }
            _ = lane.removeFirst()
            if lane.key.isAck, let ackId = head.ackId, !seenAckIds.insert(ackId).inserted {
                deferredDupes.append(head)
                continue
            }
            batch.append(head)
            totalBytes += added
        }
        if !deferredDupes.isEmpty {
            lane.prepend(deferredDupes)
        }
        return batch.isEmpty ? nil : batch
    }

    private func spawnBatch(key: LaneKey, transport: TerraScaleTransport, items: [PendingEntry]) {
        Task {
            if key.isAck {
                await executeAckBatch(key: key, transport: transport, items: items)
            } else {
                await executeSendBatch(key: key, transport: transport, items: items)
            }
            self.finishSlot(key: key)
        }
    }
}

private func filterLive(_ items: [PendingEntry]) -> [PendingEntry] {
    var anyCancelled = false
    for item in items where item.isCancelled {
        anyCancelled = true
        break
    }
    if !anyCancelled { return items }
    return items.filter { !$0.isCancelled }
}

private func buildBatchBody(_ items: [PendingEntry]) -> Data {
    var total = batchPrefix.count + batchSuffix.count
    for i in items.indices {
        total += items[i].byteLength + (i > 0 ? 1 : 0)
    }
    var out = Data()
    out.reserveCapacity(total)
    out.append(batchPrefix)
    for i in items.indices {
        if i > 0 { out.append(0x2C) }
        out.append(items[i].payloadBytes)
    }
    out.append(batchSuffix)
    return out
}

private func isContentValidationError(_ error: TerraScaleError) -> Bool {
    error.kind == .http && (error.status == 400 || error.status == 413)
}

private func executeSendBatch(key: LaneKey, transport: TerraScaleTransport, items: [PendingEntry]) async {
    let live = filterLive(items)
    if live.isEmpty { return }
    if live.count == 1, case let .send(single) = live[0] {
        await sendSingle(key: key, transport: transport, item: single)
        return
    }
    let body = buildBatchBody(live)
    do {
        let response: QueueBatchSent = try await transport.sendJSON(
            method: "POST",
            path: "\(key.queuePath)/batch",
            bodyData: body,
            idempotent: key.idempotent,
            options: nil,
            expectedRevision: key.revision,
            as: QueueBatchSent.self
        )
        guard response.messages.count == live.count else {
            let err = TerraScaleError(
                kind: .parse,
                code: "parse_error",
                message: "Batch response count \(response.messages.count) did not match request count \(live.count)."
            )
            for item in live { item.fail(err) }
            return
        }
        for i in live.indices {
            if case let .send(waiter) = live[i] {
                waiter.succeed(response.messages[i])
            }
        }
    } catch let error as TerraScaleError {
        if isContentValidationError(error) {
            await fallbackSendIndividually(key: key, transport: transport, items: live)
        } else {
            for item in live { item.fail(error) }
        }
    } catch {
        let err = TerraScaleError(
            kind: .network,
            code: "network_error",
            message: "Batch request failed: \(error.localizedDescription)"
        )
        for item in live { item.fail(err) }
    }
}

private func executeAckBatch(key: LaneKey, transport: TerraScaleTransport, items: [PendingEntry]) async {
    let live = filterLive(items)
    if live.isEmpty { return }
    if live.count == 1, case let .ack(single) = live[0] {
        await ackSingle(key: key, transport: transport, item: single)
        return
    }
    let body = buildBatchBody(live)
    do {
        let response: QueueAckBatchResponse = try await transport.sendJSON(
            method: "POST",
            path: "\(key.queuePath)/ack/batch",
            bodyData: body,
            idempotent: false,
            options: nil,
            expectedRevision: key.revision,
            as: QueueAckBatchResponse.self
        )
        let lostSet = response.lost.isEmpty ? nil : Set(response.lost)
        for item in live {
            if case let .ack(waiter) = item {
                if let lostSet, lostSet.contains(waiter.id) {
                    waiter.fail(leaseLostError())
                } else {
                    waiter.succeed(QueueMutation(id: waiter.id, expiresAt: nil))
                }
            }
        }
    } catch let error as TerraScaleError {
        if isContentValidationError(error) {
            await fallbackAckIndividually(key: key, transport: transport, items: live)
        } else {
            for item in live { item.fail(error) }
        }
    } catch {
        let err = TerraScaleError(
            kind: .network,
            code: "network_error",
            message: "Batch ack request failed: \(error.localizedDescription)"
        )
        for item in live { item.fail(err) }
    }
}

private func fallbackSendIndividually(key: LaneKey, transport: TerraScaleTransport, items: [PendingEntry]) async {
    let workers = min(4, items.count)
    await withTaskGroup(of: Void.self) { group in
        var next = 0
        for _ in 0..<workers {
            let start = next
            next += 1
            group.addTask {
                var i = start
                while i < items.count {
                    if case let .send(waiter) = items[i], !waiter.isCancelled {
                        await sendSingle(key: key, transport: transport, item: waiter)
                    }
                    i += workers
                }
            }
        }
    }
}

private func fallbackAckIndividually(key: LaneKey, transport: TerraScaleTransport, items: [PendingEntry]) async {
    let workers = min(4, items.count)
    await withTaskGroup(of: Void.self) { group in
        var next = 0
        for _ in 0..<workers {
            let start = next
            next += 1
            group.addTask {
                var i = start
                while i < items.count {
                    if case let .ack(waiter) = items[i], !waiter.isCancelled {
                        await ackSingle(key: key, transport: transport, item: waiter)
                    }
                    i += workers
                }
            }
        }
    }
}

private func sendSingle(key: LaneKey, transport: TerraScaleTransport, item: SendWaiter) async {
    do {
        let sent: QueueSent = try await transport.sendJSON(
            method: "POST",
            path: "\(key.queuePath)/send",
            bodyData: item.payloadBytes,
            idempotent: key.idempotent,
            options: nil,
            expectedRevision: key.revision,
            as: QueueSent.self
        )
        item.succeed(sent)
    } catch let error as TerraScaleError {
        item.fail(error)
    } catch {
        item.fail(
            TerraScaleError(
                kind: .network,
                code: "network_error",
                message: "Send request failed: \(error.localizedDescription)"
            )
        )
    }
}

private func ackSingle(key: LaneKey, transport: TerraScaleTransport, item: AckWaiter) async {
    do {
        let mutation: QueueMutation = try await transport.sendJSON(
            method: "POST",
            path: "\(key.queuePath)/ack",
            bodyData: item.payloadBytes,
            idempotent: false,
            options: nil,
            expectedRevision: key.revision,
            as: QueueMutation.self
        )
        item.succeed(mutation)
    } catch let error as TerraScaleError {
        item.fail(error)
    } catch {
        item.fail(
            TerraScaleError(
                kind: .network,
                code: "network_error",
                message: "Ack request failed: \(error.localizedDescription)"
            )
        )
    }
}
