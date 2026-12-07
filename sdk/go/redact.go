package terrascale

import (
	"fmt"
	"io"
	"net/http"
	"reflect"
	"slices"
	"strings"
)

var headerType = reflect.TypeFor[http.Header]()

func formatRedacted(w io.Writer, v any, secrets ...string) {
	rv := reflect.ValueOf(v)
	rt := rv.Type()
	var b strings.Builder
	b.WriteString(rt.Name())
	b.WriteByte('{')
	first := true
	for i := range rt.NumField() {
		field := rt.Field(i)
		if !field.IsExported() {
			continue
		}
		if !first {
			b.WriteByte(' ')
		}
		first = false
		b.WriteString(field.Name)
		b.WriteByte(':')
		writeRedactedValue(&b, rv.Field(i), slices.Contains(secrets, field.Name))
	}
	b.WriteByte('}')
	io.WriteString(w, b.String())
}

func writeRedactedValue(b *strings.Builder, v reflect.Value, secret bool) {
	switch {
	case v.IsZero():
		fmt.Fprintf(b, "%+v", v.Interface())
	case secret:
		b.WriteString("[redacted]")
	case v.Type() == headerType:
		writeHeaderNames(b, v.Interface().(http.Header))
	case v.Kind() == reflect.Pointer || v.Kind() == reflect.Func || v.Kind() == reflect.Interface && v.Elem().Kind() == reflect.Pointer:
		fmt.Fprintf(b, "%p", v.Interface())
	case v.Kind() == reflect.Interface:
		b.WriteString(v.Elem().Type().String())
	default:
		fmt.Fprintf(b, "%+v", v.Interface())
	}
}

func writeHeaderNames(b *strings.Builder, h http.Header) {
	names := make([]string, 0, len(h))
	for name := range h {
		names = append(names, name)
	}
	slices.Sort(names)
	b.WriteString("map[")
	for i, name := range names {
		if i > 0 {
			b.WriteByte(' ')
		}
		b.WriteString(name)
		b.WriteString(":[redacted]")
	}
	b.WriteByte(']')
}

func formatHandle(w io.Writer, name string, p any) {
	fmt.Fprintf(w, "&%s{%p}", name, p)
}

func (o ClientOptions) Format(f fmt.State, _ rune) {
	formatRedacted(f, o, "APIKey", "Token")
}

func (o RequestOptions) Format(f fmt.State, _ rune)     { formatRedacted(f, o) }
func (o LiveSessionOptions) Format(f fmt.State, _ rune) { formatRedacted(f, o) }
func (o SubscribeOptions) Format(f fmt.State, _ rune)   { formatRedacted(f, o) }
func (o ObjectMetadata) Format(f fmt.State, _ rune)     { formatRedacted(f, o) }
func (o DownloadedObject) Format(f fmt.State, _ rune)   { formatRedacted(f, o) }
func (o DownloadedBackup) Format(f fmt.State, _ rune)   { formatRedacted(f, o) }
func (o LiveCacheOptions) Format(f fmt.State, _ rune)   { formatRedacted(f, o) }

func (r RegisterRequest) Format(f fmt.State, _ rune) { formatRedacted(f, r, "Password") }
func (r LoginRequest) Format(f fmt.State, _ rune)    { formatRedacted(f, r, "Password") }
func (r AuthResponse) Format(f fmt.State, _ rune)    { formatRedacted(f, r, "Token") }
func (r MfaChallengeResponse) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ChallengeToken")
}
func (r MfaSetup) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Secret", "OtpauthURI", "RecoveryCodes")
}
func (r MfaDisableInput) Format(f fmt.State, _ rune) { formatRedacted(f, r, "Password", "Code") }
func (r MfaChallengeInput) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ChallengeToken", "Code")
}
func (r ChangePasswordRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "CurrentPassword", "NewPassword")
}
func (r VerifyEmailRequest) Format(f fmt.State, _ rune) { formatRedacted(f, r, "Token") }
func (r ResetPasswordRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Token", "NewPassword")
}
func (r CreatedOAuthClientResponse) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ClientSecret")
}
func (r ExchangeCodeRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ClientSecret", "Code", "CodeVerifier")
}
func (r RefreshTokenRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ClientSecret", "RefreshToken")
}
func (r RevokeTokenRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ClientSecret", "Token")
}
func (r OAuthTokenResponse) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "AccessToken", "RefreshToken", "IDToken")
}
func (r CreatedApiKeyResponse) Format(f fmt.State, _ rune) { formatRedacted(f, r, "Secret") }
func (r CreatedProjectInviteResponse) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Token", "AcceptURL")
}
func (r CreatedWebhookResponse) Format(f fmt.State, _ rune) { formatRedacted(f, r, "Secret") }
func (r RotatedWebhookSecretResponse) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Secret")
}

func (s *LiveSession) Format(f fmt.State, _ rune)    { formatHandle(f, "LiveSession", s) }
func (c *LiveQueryCache) Format(f fmt.State, _ rune) { formatHandle(f, "LiveQueryCache", c) }
func (s *CollectionSubscription[T]) Format(f fmt.State, _ rune) {
	formatHandle(f, "CollectionSubscription", s)
}
