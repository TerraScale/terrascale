package terrascale

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"math"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"
)

const DefaultWebhookToleranceSeconds = 300

type VerifyWebhookOptions struct {
	ToleranceSeconds *float64
	DisableTolerance bool
	Now              time.Time
}

type VerifiedWebhookSignature struct {
	Timestamp      int64
	SignatureIndex int
}

type ParsedWebhookSignature struct {
	Timestamp  int64
	Signatures []string
}

func ParseWebhookSignature(header string) (ParsedWebhookSignature, bool) {
	if trimSignatureSpace(header) == "" {
		return ParsedWebhookSignature{}, false
	}
	var timestamp int64
	hasTimestamp := false
	var signatures []string
	rest := header
	for {
		part := rest
		next := strings.IndexByte(rest, ',')
		if next >= 0 {
			part = rest[:next]
		}
		if index := strings.IndexByte(part, '='); index > 0 {
			name := trimSignatureSpace(part[:index])
			value := trimSignatureSpace(part[index+1:])
			if name == "t" && !hasTimestamp && isTimestampDigits(value) {
				parsed, err := strconv.ParseInt(value, 10, 64)
				if err == nil {
					timestamp = parsed
					hasTimestamp = true
				}
			} else if name == "v1" && isHexSignature(value) {
				signatures = append(signatures, strings.ToLower(value))
			}
		}
		if next < 0 {
			break
		}
		rest = rest[next+1:]
	}
	if !hasTimestamp || len(signatures) == 0 {
		return ParsedWebhookSignature{}, false
	}
	return ParsedWebhookSignature{Timestamp: timestamp, Signatures: signatures}, true
}

func SignWebhookSignature(secret string, timestamp int64, payload []byte) string {
	return "t=" + strconv.FormatInt(timestamp, 10) + ",v1=" + hex.EncodeToString(computeWebhookMAC(secret, timestamp, payload))
}

func VerifyWebhookSignature(secret, signatureHeader string, payload []byte, opts *VerifyWebhookOptions) (*VerifiedWebhookSignature, error) {
	if opts != nil && !opts.DisableTolerance && opts.ToleranceSeconds != nil && *opts.ToleranceSeconds < 0 {
		return nil, validationError("VerifyWebhookOptions.ToleranceSeconds must not be negative.")
	}
	if secret == "" {
		return nil, NewSdkError(KindInvalid, CodeMissingSecret, "A non-empty webhook signing secret is required.", 0, nil)
	}
	if trimSignatureSpace(signatureHeader) == "" {
		return nil, NewSdkError(KindInvalid, CodeSignatureMissing, "The X-TerraScale-Signature header is missing.", 0, nil)
	}
	parsed, ok := ParseWebhookSignature(signatureHeader)
	if !ok {
		return nil, NewSdkError(KindInvalid, CodeSignatureMalformed, "The signature header must look like 't=<unix seconds>,v1=<hex sha256>'.", 0, nil)
	}
	tolerance := float64(DefaultWebhookToleranceSeconds)
	enforce := true
	var now time.Time
	if opts != nil {
		if opts.DisableTolerance {
			enforce = false
		} else if opts.ToleranceSeconds != nil {
			tolerance = *opts.ToleranceSeconds
		}
		now = opts.Now
	}
	if enforce && !math.IsNaN(tolerance) && !math.IsInf(tolerance, 0) {
		if now.IsZero() {
			now = time.Now()
		}
		nowSeconds := math.Floor(float64(now.UnixMilli()) / 1000)
		if math.Abs(nowSeconds-float64(parsed.Timestamp)) > tolerance {
			return nil, NewSdkError(KindInvalid, CodeSignatureExpired, "The signature timestamp is outside the "+strconv.FormatFloat(tolerance, 'f', -1, 64)+"s tolerance window.", 0, nil)
		}
	}
	expected := computeWebhookMAC(secret, parsed.Timestamp, payload)
	matched := -1
	var decoded [sha256.Size]byte
	for index, signature := range parsed.Signatures {
		if _, err := hex.Decode(decoded[:], []byte(signature)); err != nil {
			continue
		}
		if hmac.Equal(expected, decoded[:]) && matched < 0 {
			matched = index
		}
	}
	if matched < 0 {
		return nil, NewSdkError(KindInvalid, CodeSignatureMismatch, "No v1 signature matched the payload.", 0, nil)
	}
	return &VerifiedWebhookSignature{Timestamp: parsed.Timestamp, SignatureIndex: matched}, nil
}

func computeWebhookMAC(secret string, timestamp int64, payload []byte) []byte {
	mac := hmac.New(sha256.New, []byte(secret))
	var prefix [24]byte
	b := strconv.AppendInt(prefix[:0], timestamp, 10)
	b = append(b, '.')
	mac.Write(b)
	mac.Write(payload)
	return mac.Sum(nil)
}

func isTimestampDigits(value string) bool {
	if len(value) == 0 || len(value) > 15 {
		return false
	}
	for i := 0; i < len(value); i++ {
		if value[i] < '0' || value[i] > '9' {
			return false
		}
	}
	return true
}

func isHexSignature(value string) bool {
	if len(value) != 64 {
		return false
	}
	for i := 0; i < len(value); i++ {
		c := value[i]
		if !(('0' <= c && c <= '9') || ('a' <= c && c <= 'f') || ('A' <= c && c <= 'F')) {
			return false
		}
	}
	return true
}

func trimSignatureSpace(s string) string {
	start := 0
	for start < len(s) {
		r, size := utf8.DecodeRuneInString(s[start:])
		if !isSignatureSpace(r) {
			break
		}
		start += size
	}
	end := len(s)
	for end > start {
		r, size := utf8.DecodeLastRuneInString(s[start:end])
		if !isSignatureSpace(r) {
			break
		}
		end -= size
	}
	return s[start:end]
}

func isSignatureSpace(r rune) bool {
	switch r {
	case ' ', '\t', '\n', '\v', '\f', '\r':
		return true
	}
	return r >= 0xa0 && isUnicodeSpace(r)
}
