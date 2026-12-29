package ts

import "encoding/base64"

type XMLSignResult struct {
	CertificateNotAfter string `json:"certificateNotAfter"`
	SignedXML           []byte `json:"-"`
}

type CertificateInfo struct {
	Subject      string `json:"subject"`
	Issuer       string `json:"issuer"`
	SerialNumber string `json:"serialNumber"`
	NotBefore    string `json:"notBefore"`
	NotAfter     string `json:"notAfter"`
}

type verifyResult struct {
	Valid bool `json:"valid"`
}

type CryptoClient struct{}

var Crypto = CryptoClient{}

func (CryptoClient) SignXML(certificate, referenceID, algorithm string, xmlBody []byte) (*XMLSignResult, error) {
	fields := map[string]any{
		"certificate": certificate,
		"referenceId": referenceID,
		"algorithm":   algorithm,
	}
	res, body, err := callHost[XMLSignResult](ModuleCrypto, withOp("signXml", fields), xmlBody)
	if err != nil {
		return nil, err
	}
	res.SignedXML = body
	return &res, nil
}

func (CryptoClient) Sign(key, algorithm string, data []byte) ([]byte, error) {
	fields := map[string]any{
		"key":       key,
		"algorithm": algorithm,
	}
	_, sig, err := callHostRaw(ModuleCrypto, withOp("sign", fields), data)
	if err != nil {
		return nil, err
	}
	return sig, nil
}

func (CryptoClient) Verify(key, algorithm string, data []byte, signature []byte) (bool, error) {
	fields := map[string]any{
		"key":       key,
		"algorithm": algorithm,
		"signature": base64.StdEncoding.EncodeToString(signature),
	}
	res, _, err := callHost[verifyResult](ModuleCrypto, withOp("verify", fields), data)
	if err != nil {
		return false, err
	}
	return res.Valid, nil
}

func (CryptoClient) Certificate(certificate string) (*CertificateInfo, error) {
	res, _, err := callHost[CertificateInfo](ModuleCrypto, withOp("certificate", map[string]any{"certificate": certificate}), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (CryptoClient) Hash(algorithm string, data []byte) ([]byte, error) {
	_, digest, err := callHostRaw(ModuleCrypto, withOp("hash", map[string]any{"algorithm": algorithm}), data)
	if err != nil {
		return nil, err
	}
	return digest, nil
}

func (CryptoClient) HMAC(secret, algorithm string, data []byte) ([]byte, error) {
	fields := map[string]any{
		"secret":    secret,
		"algorithm": algorithm,
	}
	_, mac, err := callHostRaw(ModuleCrypto, withOp("hmac", fields), data)
	if err != nil {
		return nil, err
	}
	return mac, nil
}

func (CryptoClient) Random(n int) ([]byte, error) {
	_, b, err := callHostRaw(ModuleCrypto, withOp("random", map[string]any{"bytes": n}), nil)
	if err != nil {
		return nil, err
	}
	return b, nil
}
