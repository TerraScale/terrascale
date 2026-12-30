import Foundation
#if canImport(Glibc)
import Glibc
#endif

#if !canImport(Darwin)
final class OpenSslTlsLibrary: @unchecked Sendable {
    static let shared: OpenSslTlsLibrary? = OpenSslTlsLibrary()

    typealias TlsClientMethodFn = @convention(c) () -> OpaquePointer?
    typealias SslCtxNewFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias SslCtxSetVerifyFn = @convention(c) (OpaquePointer?, Int32, UnsafeMutableRawPointer?) -> Void
    typealias SslCtxSetDefaultVerifyPathsFn = @convention(c) (OpaquePointer?) -> Int32
    typealias SslCtxLoadVerifyLocationsFn = @convention(c) (OpaquePointer?, UnsafePointer<CChar>?, UnsafePointer<CChar>?) -> Int32
    typealias SslNewFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias SslFreeFn = @convention(c) (OpaquePointer?) -> Void
    typealias SslSetBioFn = @convention(c) (OpaquePointer?, OpaquePointer?, OpaquePointer?) -> Void
    typealias SslCtrlFn = @convention(c) (OpaquePointer?, Int32, Int, UnsafeMutableRawPointer?) -> Int
    typealias SslSet1HostFn = @convention(c) (OpaquePointer?, UnsafePointer<CChar>?) -> Int32
    typealias SslGet0ParamFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias SslConnectFn = @convention(c) (OpaquePointer?) -> Int32
    typealias SslReadFn = @convention(c) (OpaquePointer?, UnsafeMutableRawPointer?, Int32) -> Int32
    typealias SslWriteFn = @convention(c) (OpaquePointer?, UnsafeRawPointer?, Int32) -> Int32
    typealias SslShutdownFn = @convention(c) (OpaquePointer?) -> Int32
    typealias SslGetErrorFn = @convention(c) (OpaquePointer?, Int32) -> Int32
    typealias SslGetVerifyResultFn = @convention(c) (OpaquePointer?) -> Int
    typealias ErrClearErrorFn = @convention(c) () -> Void
    typealias BioSMemFn = @convention(c) () -> OpaquePointer?
    typealias BioNewFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias BioWriteFn = @convention(c) (OpaquePointer?, UnsafeRawPointer?, Int32) -> Int32
    typealias BioReadFn = @convention(c) (OpaquePointer?, UnsafeMutableRawPointer?, Int32) -> Int32
    typealias BioCtrlPendingFn = @convention(c) (OpaquePointer?) -> Int
    typealias X509VerifyParamSet1IpAscFn = @convention(c) (OpaquePointer?, UnsafePointer<CChar>?) -> Int32

    private let sslHandle: UnsafeMutableRawPointer
    private let cryptoHandle: UnsafeMutableRawPointer
    let ctx: OpaquePointer
    let sslNew: SslNewFn
    let sslFree: SslFreeFn
    let sslSetBio: SslSetBioFn
    let sslCtrl: SslCtrlFn
    let sslSet1Host: SslSet1HostFn
    let sslGet0Param: SslGet0ParamFn
    let sslConnect: SslConnectFn
    let sslRead: SslReadFn
    let sslWrite: SslWriteFn
    let sslShutdown: SslShutdownFn
    let sslGetError: SslGetErrorFn
    let sslGetVerifyResult: SslGetVerifyResultFn
    let errClearError: ErrClearErrorFn
    let bioSMem: BioSMemFn
    let bioNew: BioNewFn
    let bioWrite: BioWriteFn
    let bioRead: BioReadFn
    let bioCtrlPending: BioCtrlPendingFn
    let set1IpAsc: X509VerifyParamSet1IpAscFn

    private static func openFirst(_ names: [String]) -> UnsafeMutableRawPointer? {
        for name in names {
            if let handle = dlopen(name, RTLD_LAZY | RTLD_LOCAL) {
                return handle
            }
        }
        return nil
    }

    private static func load<T>(_ handle: UnsafeMutableRawPointer, _ name: String, as _: T.Type) -> T? {
        guard let sym = dlsym(handle, name) else { return nil }
        return unsafeBitCast(sym, to: T.self)
    }

    private init?() {
        guard let ssl = Self.openFirst(["libssl.so.3", "libssl.so", "libssl.so.1.1"]),
              let crypto = Self.openFirst(["libcrypto.so.3", "libcrypto.so", "libcrypto.so.1.1"]) else {
            return nil
        }
        self.sslHandle = ssl
        self.cryptoHandle = crypto
        guard let tlsClientMethod = Self.load(ssl, "TLS_client_method", as: TlsClientMethodFn.self),
              let sslCtxNew = Self.load(ssl, "SSL_CTX_new", as: SslCtxNewFn.self),
              let sslCtxSetVerify = Self.load(ssl, "SSL_CTX_set_verify", as: SslCtxSetVerifyFn.self),
              let sslCtxSetDefault = Self.load(ssl, "SSL_CTX_set_default_verify_paths", as: SslCtxSetDefaultVerifyPathsFn.self),
              let sslCtxLoadVerify = Self.load(ssl, "SSL_CTX_load_verify_locations", as: SslCtxLoadVerifyLocationsFn.self),
              let sslNew = Self.load(ssl, "SSL_new", as: SslNewFn.self),
              let sslFree = Self.load(ssl, "SSL_free", as: SslFreeFn.self),
              let sslSetBio = Self.load(ssl, "SSL_set_bio", as: SslSetBioFn.self),
              let sslCtrl = Self.load(ssl, "SSL_ctrl", as: SslCtrlFn.self),
              let sslSet1Host = Self.load(ssl, "SSL_set1_host", as: SslSet1HostFn.self),
              let sslGet0Param = Self.load(ssl, "SSL_get0_param", as: SslGet0ParamFn.self),
              let sslConnect = Self.load(ssl, "SSL_connect", as: SslConnectFn.self),
              let sslRead = Self.load(ssl, "SSL_read", as: SslReadFn.self),
              let sslWrite = Self.load(ssl, "SSL_write", as: SslWriteFn.self),
              let sslShutdown = Self.load(ssl, "SSL_shutdown", as: SslShutdownFn.self),
              let sslGetError = Self.load(ssl, "SSL_get_error", as: SslGetErrorFn.self),
              let sslGetVerifyResult = Self.load(ssl, "SSL_get_verify_result", as: SslGetVerifyResultFn.self),
              let errClearError = Self.load(crypto, "ERR_clear_error", as: ErrClearErrorFn.self),
              let bioSMem = Self.load(crypto, "BIO_s_mem", as: BioSMemFn.self),
              let bioNew = Self.load(crypto, "BIO_new", as: BioNewFn.self),
              let bioWrite = Self.load(crypto, "BIO_write", as: BioWriteFn.self),
              let bioRead = Self.load(crypto, "BIO_read", as: BioReadFn.self),
              let bioCtrlPending = Self.load(crypto, "BIO_ctrl_pending", as: BioCtrlPendingFn.self),
              let set1IpAsc = Self.load(crypto, "X509_VERIFY_PARAM_set1_ip_asc", as: X509VerifyParamSet1IpAscFn.self),
              let method = tlsClientMethod(),
              let ctx = sslCtxNew(method) else {
            return nil
        }
        sslCtxSetVerify(ctx, 1, nil)
        _ = sslCtxSetDefault(ctx)
        if let certFile = ProcessInfo.processInfo.environment["SSL_CERT_FILE"], !certFile.isEmpty {
            _ = certFile.withCString { sslCtxLoadVerify(ctx, $0, nil) }
        }
        if let certDir = ProcessInfo.processInfo.environment["SSL_CERT_DIR"], !certDir.isEmpty {
            _ = certDir.withCString { sslCtxLoadVerify(ctx, nil, $0) }
        }
        self.ctx = ctx
        self.sslNew = sslNew
        self.sslFree = sslFree
        self.sslSetBio = sslSetBio
        self.sslCtrl = sslCtrl
        self.sslSet1Host = sslSet1Host
        self.sslGet0Param = sslGet0Param
        self.sslConnect = sslConnect
        self.sslRead = sslRead
        self.sslWrite = sslWrite
        self.sslShutdown = sslShutdown
        self.sslGetError = sslGetError
        self.sslGetVerifyResult = sslGetVerifyResult
        self.errClearError = errClearError
        self.bioSMem = bioSMem
        self.bioNew = bioNew
        self.bioWrite = bioWrite
        self.bioRead = bioRead
        self.bioCtrlPending = bioCtrlPending
        self.set1IpAsc = set1IpAsc
    }

    func createSession(host: String) -> (ssl: OpaquePointer, rbio: OpaquePointer, wbio: OpaquePointer)? {
        guard let ssl = sslNew(ctx),
              let rbio = bioNew(bioSMem()),
              let wbio = bioNew(bioSMem()) else {
            return nil
        }
        sslSetBio(ssl, rbio, wbio)
        _ = sslCtrl(ssl, 33, 3, nil)
        _ = sslCtrl(ssl, 123, 0x0303, nil)
        var v4 = in_addr()
        var v6 = in6_addr()
        let isIp = host.withCString { ptr in
            inet_pton(AF_INET, ptr, &v4) == 1 || inet_pton(AF_INET6, ptr, &v6) == 1
        }
        let ok = host.withCString { ptr -> Bool in
            if isIp {
                guard let param = sslGet0Param(ssl) else { return false }
                return set1IpAsc(param, ptr) == 1
            }
            _ = sslCtrl(ssl, 55, 0, UnsafeMutableRawPointer(mutating: ptr))
            return sslSet1Host(ssl, ptr) == 1
        }
        guard ok else {
            sslFree(ssl)
            return nil
        }
        return (ssl, rbio, wbio)
    }
}
#endif
