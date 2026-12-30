part of 'terrascale.dart';

final class CryptoSignXmlResult {
  final String certificateNotAfter;
  const CryptoSignXmlResult({required this.certificateNotAfter});
  factory CryptoSignXmlResult.fromJson(Json data) => CryptoSignXmlResult(
    certificateNotAfter: data["certificateNotAfter"] as String
  );
  Json toJson() => {"certificateNotAfter": certificateNotAfter};
}

Binary<CryptoSignXmlResult> cryptoSignXml({required String certificate, required String referenceId, required String algorithm, Uint8List? body}) {
  final reply = hostCall("ts_crypto", "signXml", {"certificate": certificate, "referenceId": referenceId, "algorithm": algorithm}, body);
  return Binary(CryptoSignXmlResult.fromJson(reply.meta as Json), reply.body);
}

Binary<Json> cryptoSign({required String key, required String algorithm, Uint8List? body}) {
  final reply = hostCall("ts_crypto", "sign", {"key": key, "algorithm": algorithm}, body);
  return Binary(reply.meta as Json, reply.body);
}

final class CryptoVerifyResult {
  final bool valid;
  const CryptoVerifyResult({required this.valid});
  factory CryptoVerifyResult.fromJson(Json data) => CryptoVerifyResult(
    valid: data["valid"] as bool
  );
  Json toJson() => {"valid": valid};
}

CryptoVerifyResult cryptoVerify({required String key, required String algorithm, required String signature, Uint8List? body}) {
  final reply = hostCall("ts_crypto", "verify", {"key": key, "algorithm": algorithm, "signature": signature}, body);
  return CryptoVerifyResult.fromJson(reply.meta as Json);
}

final class CryptoCertificateResult {
  final String subject;
  final String issuer;
  final String serialNumber;
  final String notBefore;
  final String notAfter;
  const CryptoCertificateResult({required this.subject, required this.issuer, required this.serialNumber, required this.notBefore, required this.notAfter});
  factory CryptoCertificateResult.fromJson(Json data) => CryptoCertificateResult(
    subject: data["subject"] as String,
    issuer: data["issuer"] as String,
    serialNumber: data["serialNumber"] as String,
    notBefore: data["notBefore"] as String,
    notAfter: data["notAfter"] as String
  );
  Json toJson() => {"subject": subject, "issuer": issuer, "serialNumber": serialNumber, "notBefore": notBefore, "notAfter": notAfter};
}

CryptoCertificateResult cryptoCertificate({required String certificate}) {
  final reply = hostCall("ts_crypto", "certificate", {"certificate": certificate});
  return CryptoCertificateResult.fromJson(reply.meta as Json);
}

Binary<Json> cryptoHash({required String algorithm, Uint8List? body}) {
  final reply = hostCall("ts_crypto", "hash", {"algorithm": algorithm}, body);
  return Binary(reply.meta as Json, reply.body);
}

Binary<Json> cryptoHmac({required String secret, required String algorithm, Uint8List? body}) {
  final reply = hostCall("ts_crypto", "hmac", {"secret": secret, "algorithm": algorithm}, body);
  return Binary(reply.meta as Json, reply.body);
}

Binary<Json> cryptoRandom({required int bytes}) {
  final reply = hostCall("ts_crypto", "random", {"bytes": bytes});
  return Binary(reply.meta as Json, reply.body);
}
