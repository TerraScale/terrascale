import { callHost, callHostRaw } from "../host.ts";
import { ok, type HostError, type Result } from "../result.ts";

export type XmlSignAlgorithm = "rsa-sha1" | "rsa-sha256";
export type SignAlgorithm = "rsa-pkcs1-sha256" | "rsa-pss-sha256" | "ecdsa-p256-sha256" | "ed25519";
export type HashAlgorithm = "sha256" | "sha384" | "sha512" | "sha1" | "md5";
export type HmacAlgorithm = "sha1" | "sha256" | "sha512";

export interface XmlSignResult {
  readonly certificateNotAfter: string;
  readonly xml: Uint8Array;
}

export interface CertificateInfo {
  readonly subject: string;
  readonly issuer: string;
  readonly serialNumber: string;
  readonly notBefore: string;
  readonly notAfter: string;
}

export interface CryptoClient {
  signXml(
    certificate: string,
    referenceId: string,
    algorithm: XmlSignAlgorithm,
    xml: Uint8Array,
  ): Result<XmlSignResult, HostError>;
  sign(key: string, algorithm: SignAlgorithm, data: Uint8Array): Result<Uint8Array, HostError>;
  verify(
    key: string,
    algorithm: SignAlgorithm,
    signatureBase64: string,
    data: Uint8Array,
  ): Result<boolean, HostError>;
  certificate(certificate: string): Result<CertificateInfo, HostError>;
  hash(algorithm: HashAlgorithm, data: Uint8Array): Result<Uint8Array, HostError>;
  hmac(secret: string, algorithm: HmacAlgorithm, data: Uint8Array): Result<Uint8Array, HostError>;
  random(bytes: number): Result<Uint8Array, HostError>;
}

export function createCryptoClient(): CryptoClient {
  return {
    signXml(certificate, referenceId, algorithm, xml) {
      const response = callHostRaw<{ readonly certificateNotAfter: string }>(
        "ts_crypto",
        { op: "signXml", certificate, referenceId, algorithm },
        xml,
      );
      if (!response.ok) {
        return response;
      }
      return ok({
        certificateNotAfter: response.data.result.certificateNotAfter,
        xml: response.data.body,
      });
    },
    sign(key, algorithm, data) {
      const response = callHostRaw<unknown>(
        "ts_crypto",
        { op: "sign", key, algorithm },
        data,
      );
      if (!response.ok) {
        return response;
      }
      return ok(response.data.body);
    },
    verify(key, algorithm, signatureBase64, data) {
      const response = callHost<{ readonly valid: boolean }>(
        "ts_crypto",
        { op: "verify", key, algorithm, signature: signatureBase64 },
        data,
      );
      if (!response.ok) {
        return response;
      }
      return ok(response.data.valid);
    },
    certificate(certificate) {
      return callHost<CertificateInfo>("ts_crypto", { op: "certificate", certificate });
    },
    hash(algorithm, data) {
      const response = callHostRaw<unknown>("ts_crypto", { op: "hash", algorithm }, data);
      if (!response.ok) {
        return response;
      }
      return ok(response.data.body);
    },
    hmac(secret, algorithm, data) {
      const response = callHostRaw<unknown>("ts_crypto", { op: "hmac", secret, algorithm }, data);
      if (!response.ok) {
        return response;
      }
      return ok(response.data.body);
    },
    random(bytes) {
      const response = callHostRaw<unknown>("ts_crypto", { op: "random", bytes });
      if (!response.ok) {
        return response;
      }
      return ok(response.data.body);
    },
  };
}
