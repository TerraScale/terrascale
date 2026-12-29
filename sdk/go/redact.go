package terrascale

import (
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"reflect"
	"slices"
	"strings"
)

var headerType = reflect.TypeFor[http.Header]()

func redactedText(v any, secrets ...string) string {
	var b strings.Builder
	formatRedacted(&b, v, secrets...)
	return b.String()
}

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

func logRedacted(v any, secrets ...string) slog.Value {
	rv := reflect.ValueOf(v)
	rt := rv.Type()
	attrs := make([]slog.Attr, 0, rt.NumField())
	for i := range rt.NumField() {
		field := rt.Field(i)
		if field.IsExported() {
			attrs = append(attrs, slog.Attr{Key: field.Name, Value: redactedLogValue(rv.Field(i), slices.Contains(secrets, field.Name))})
		}
	}
	return slog.GroupValue(attrs...)
}

func redactedLogValue(v reflect.Value, secret bool) slog.Value {
	switch {
	case v.IsZero() && v.Kind() == reflect.Func:
		return slog.AnyValue(nil)
	case v.IsZero():
		return slog.AnyValue(v.Interface())
	case secret:
		return slog.StringValue("[redacted]")
	case v.Type() == headerType:
		return headerNamesLogValue(v.Interface().(http.Header))
	case v.Kind() == reflect.Pointer || v.Kind() == reflect.Func || v.Kind() == reflect.Interface && v.Elem().Kind() == reflect.Pointer:
		return slog.StringValue(fmt.Sprintf("%p", v.Interface()))
	case v.Kind() == reflect.Interface:
		return slog.StringValue(v.Elem().Type().String())
	}
	return slog.AnyValue(v.Interface())
}

func headerNamesLogValue(h http.Header) slog.Value {
	names := make([]string, 0, len(h))
	for name := range h {
		names = append(names, name)
	}
	slices.Sort(names)
	attrs := make([]slog.Attr, len(names))
	for i, name := range names {
		attrs[i] = slog.String(name, "[redacted]")
	}
	return slog.GroupValue(attrs...)
}

func handleText(name string, p any) string {
	return fmt.Sprintf("&%s{%p}", name, p)
}

func formatHandle(w io.Writer, name string, p any) {
	io.WriteString(w, handleText(name, p))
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
func (o DownloadedExport) String() string               { return redactedText(o) }
func (o DownloadedExport) GoString() string             { return redactedText(o) }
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
func (r AccountStepUp) Format(f fmt.State, _ rune)   { formatRedacted(f, r, "Password", "Code") }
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

func (o ClientOptions) LogValue() slog.Value        { return logRedacted(o, "APIKey", "Token") }
func (o RequestOptions) LogValue() slog.Value       { return logRedacted(o) }
func (o LiveSessionOptions) LogValue() slog.Value   { return logRedacted(o) }
func (o SubscribeOptions) LogValue() slog.Value     { return logRedacted(o) }
func (o ObjectMetadata) LogValue() slog.Value       { return logRedacted(o) }
func (o DownloadedObject) LogValue() slog.Value     { return logRedacted(o) }
func (o DownloadedBackup) LogValue() slog.Value     { return logRedacted(o) }
func (o DownloadedExport) LogValue() slog.Value     { return logRedacted(o) }
func (o LiveCacheOptions) LogValue() slog.Value     { return logRedacted(o) }
func (r RegisterRequest) LogValue() slog.Value      { return logRedacted(r, "Password") }
func (r LoginRequest) LogValue() slog.Value         { return logRedacted(r, "Password") }
func (r AuthResponse) LogValue() slog.Value         { return logRedacted(r, "Token") }
func (r MfaChallengeResponse) LogValue() slog.Value { return logRedacted(r, "ChallengeToken") }
func (r MfaSetup) LogValue() slog.Value {
	return logRedacted(r, "Secret", "OtpauthURI", "RecoveryCodes")
}
func (r AccountStepUp) LogValue() slog.Value     { return logRedacted(r, "Password", "Code") }
func (r MfaDisableInput) LogValue() slog.Value   { return logRedacted(r, "Password", "Code") }
func (r MfaChallengeInput) LogValue() slog.Value { return logRedacted(r, "ChallengeToken", "Code") }
func (r ChangePasswordRequest) LogValue() slog.Value {
	return logRedacted(r, "CurrentPassword", "NewPassword")
}
func (r VerifyEmailRequest) LogValue() slog.Value         { return logRedacted(r, "Token") }
func (r ResetPasswordRequest) LogValue() slog.Value       { return logRedacted(r, "Token", "NewPassword") }
func (r CreatedOAuthClientResponse) LogValue() slog.Value { return logRedacted(r, "ClientSecret") }
func (r ExchangeCodeRequest) LogValue() slog.Value {
	return logRedacted(r, "ClientSecret", "Code", "CodeVerifier")
}
func (r RefreshTokenRequest) LogValue() slog.Value {
	return logRedacted(r, "ClientSecret", "RefreshToken")
}
func (r RevokeTokenRequest) LogValue() slog.Value { return logRedacted(r, "ClientSecret", "Token") }
func (r OAuthTokenResponse) LogValue() slog.Value {
	return logRedacted(r, "AccessToken", "RefreshToken", "IDToken")
}
func (r CreatedApiKeyResponse) LogValue() slog.Value { return logRedacted(r, "Secret") }
func (r CreatedProjectInviteResponse) LogValue() slog.Value {
	return logRedacted(r, "Token", "AcceptURL")
}
func (r CreatedWebhookResponse) LogValue() slog.Value       { return logRedacted(r, "Secret") }
func (r RotatedWebhookSecretResponse) LogValue() slog.Value { return logRedacted(r, "Secret") }
func (s *LiveSession) LogValue() slog.Value {
	return slog.StringValue(handleText("LiveSession", s))
}
func (c *LiveQueryCache) LogValue() slog.Value {
	return slog.StringValue(handleText("LiveQueryCache", c))
}
func (s *CollectionSubscription[T]) LogValue() slog.Value {
	return slog.StringValue(handleText("CollectionSubscription", s))
}
