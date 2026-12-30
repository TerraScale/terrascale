import Foundation

func callFunctionRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    function: String,
    handler: String,
    args: JSONValue?,
    environment: String?,
    idempotencyKey: String?,
    options: RequestOptions?
) async throws -> JSONValue {
    let path = try buildScopedPath(projectId: projectId, segments: ["functions", function, "handlers", handler, "call"])
    var query: [(String, String)] = []
    if let environment, !environment.isEmpty {
        query.append(("environment", environment))
    }
    var headers = options?.headers ?? [:]
    if let idempotencyKey, !idempotencyKey.isEmpty {
        headers["Idempotency-Key"] = idempotencyKey
    }
    let mergedOptions = RequestOptions(
        timeout: options?.timeout,
        maxAttempts: options?.maxAttempts,
        headers: headers.isEmpty ? nil : headers
    )
    let bodyData = try JSONEncoder().encode(args ?? .null)
    return try await transport.sendJSON(
        method: "POST",
        path: path,
        query: query,
        bodyData: bodyData,
        options: mergedOptions,
        as: JSONValue.self
    )
}
