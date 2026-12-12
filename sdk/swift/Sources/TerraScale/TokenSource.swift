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
        let provider = self.provider
        let task = Task<String?, Error> {
            try await Self.invoke(provider: provider, refresh: false)
        }
        currentTask = task
        do {
            let value = try await task.value
            lastValue = value
            currentTask = nil
            return value
        } catch {
            currentTask = nil
            throw error
        }
    }

    func refresh() async throws -> String? {
        if let refreshTask {
            return try await refreshTask.value
        }
        let provider = self.provider
        let task = Task<String?, Error> {
            try await Self.invoke(provider: provider, refresh: true)
        }
        refreshTask = task
        do {
            let value = try await task.value
            lastValue = value
            refreshTask = nil
            return value
        } catch {
            refreshTask = nil
            throw error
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
