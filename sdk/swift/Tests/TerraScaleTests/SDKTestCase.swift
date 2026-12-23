import Foundation
import XCTest
import TerraScale

class SDKTestCase: XCTestCase {
    func startServer(_ handler: @escaping StubServer.Handler) throws -> StubServer {
        let server = try StubServer(handler)
        addTeardownBlock { server.stop() }
        return server
    }

    func things(_ client: TerraScaleClient, database: String = "main") -> CollectionHandle<[String: JSONValue]> {
        client.db(database).collection("things")
    }

    func sdkError<T>(
        file: StaticString = #filePath,
        line: UInt = #line,
        _ call: () async throws -> T
    ) async throws -> TerraScaleError {
        do {
            _ = try await call()
        } catch let error as TerraScaleError {
            return error
        }
        XCTFail("The call succeeded, but an error was expected.", file: file, line: line)
        throw CancellationError()
    }
}
