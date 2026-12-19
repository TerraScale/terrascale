import Foundation

public struct TokenRequest: Sendable, Equatable {
    public let refresh: Bool

    public init(refresh: Bool) {
        self.refresh = refresh
    }
}

public typealias TokenProvider = @Sendable (TokenRequest) async throws -> String?

actor TokenSource {
    private let provider: TokenProvider
    private var currentTask: Task<String?, Error>?
    private var refreshTask: Task<String?, Error>?
    private var lastValue: String?
    private var generation: UInt64 = 0
    private var lastGeneration: UInt64 = 0

    init(provider: @escaping TokenProvider) {
        self.provider = provider
    }

    var last: String? {
        lastValue
    }

    func get() async throws -> String? {
        if let refreshTask {
            return try await refreshTask.value
        }
        if let currentTask {
            return try await currentTask.value
        }
        generation &+= 1
        let callGeneration = generation
        let provider = self.provider
        let task = Task<String?, Error> {
            let value = try await Self.invoke(provider: provider, refresh: false)
            await self.record(value: value, generation: callGeneration)
            return value
        }
        currentTask = task
        defer {
            if currentTask == task {
                currentTask = nil
            }
        }
        return try await task.value
    }

    func refresh() async throws -> String? {
        if let refreshTask {
            return try await refreshTask.value
        }
        generation &+= 1
        let callGeneration = generation
        let provider = self.provider
        let task = Task<String?, Error> {
            let value = try await Self.invoke(provider: provider, refresh: true)
            await self.record(value: value, generation: callGeneration)
            return value
        }
        refreshTask = task
        defer {
            if refreshTask == task {
                refreshTask = nil
            }
        }
        return try await task.value
    }

    private func record(value: String?, generation callGeneration: UInt64) {
        if callGeneration >= lastGeneration {
            lastGeneration = callGeneration
            lastValue = value
        }
    }

    private static func invoke(provider: TokenProvider, refresh: Bool) async throws -> String? {
        do {
            let raw = try await provider(TokenRequest(refresh: refresh))
            guard let raw, !raw.isEmpty else {
                return nil
            }
            return raw
        } catch let error as TerraScaleError {
            throw error
        } catch {
            throw TerraScaleError(
                kind: .network,
                code: "token_unavailable",
                message: "The token provider failed: \(error.localizedDescription)"
            )
        }
    }
}
