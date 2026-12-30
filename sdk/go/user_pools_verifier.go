package terrascale

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"math/big"
	"strings"
	"sync"
	"time"
)

const (
	DefaultPoolVerifierPollSeconds  = 5
	DefaultPoolVerifierMaxStaleness = 15 * time.Second
	poolRevocationMemory            = time.Hour + time.Minute
	poolKeyRefreshInterval          = 10 * time.Second
	poolKeyLifetime                 = 5 * time.Minute
	poolMaxTokenSeconds             = 3600
)

type PoolClaims struct {
	Issuer        string   `json:"iss"`
	Pool          string   `json:"aud"`
	UserID        string   `json:"sub"`
	SessionID     string   `json:"sid"`
	IssuedAt      int64    `json:"iat"`
	ExpiresAt     int64    `json:"exp"`
	AuthTime      int64    `json:"auth_time"`
	Methods       []string `json:"amr"`
	Email         string   `json:"email,omitempty"`
	EmailVerified bool     `json:"email_verified"`
	Username      string   `json:"username,omitempty"`
	Name          string   `json:"name,omitempty"`
}

type PoolVerifierOptions struct {
	PollSeconds  int
	MaxStaleness time.Duration
	OnRevoked    func(PoolRevocation)
}

type PoolVerifier struct {
	pool     *UserPool
	issuer   string
	opts     PoolVerifierOptions
	cancel   context.CancelFunc
	done     chan struct{}
	mu       sync.RWMutex
	keys     map[string]*ecdsa.PublicKey
	keysAt   time.Time
	askedAt  time.Time
	revoked  map[string]time.Time
	fresh    time.Time
	cursor   int64
	keysTurn sync.Mutex
}

func (p *UserPool) NewVerifier(ctx context.Context, opts PoolVerifierOptions) (*PoolVerifier, error) {
	if opts.PollSeconds == 0 {
		opts.PollSeconds = DefaultPoolVerifierPollSeconds
	}
	if opts.MaxStaleness == 0 {
		opts.MaxStaleness = DefaultPoolVerifierMaxStaleness
	}
	if opts.PollSeconds < 1 || opts.PollSeconds > 25 || opts.MaxStaleness <= time.Duration(opts.PollSeconds)*time.Second {
		return nil, validationError("PollSeconds must be from 1 to 25 and MaxStaleness must be longer than it")
	}
	info, err := p.Get(ctx)
	if err != nil {
		return nil, err
	}
	v := &PoolVerifier{pool: p, issuer: info.Issuer, opts: opts, done: make(chan struct{}), revoked: map[string]time.Time{}}
	if err := v.loadKeys(ctx); err != nil {
		return nil, err
	}
	if err := v.restart(ctx); err != nil {
		return nil, err
	}
	background, cancel := context.WithCancel(context.WithoutCancel(ctx))
	v.cancel = cancel
	go v.follow(background)
	return v, nil
}

func (v *PoolVerifier) Close() {
	v.cancel()
	<-v.done
}

func (v *PoolVerifier) Verify(ctx context.Context, accessToken string) (*PoolClaims, error) {
	claims, err := v.read(ctx, accessToken)
	if err != nil {
		return nil, err
	}
	v.mu.RLock()
	_, ended := v.revoked[claims.SessionID]
	fresh := time.Since(v.fresh) <= v.opts.MaxStaleness
	v.mu.RUnlock()
	if ended {
		return nil, invalidPoolSession()
	}
	if !fresh {
		if _, err := v.pool.VerifySession(ctx, accessToken); err != nil {
			return nil, err
		}
	}
	return claims, nil
}

func (v *PoolVerifier) read(ctx context.Context, token string) (*PoolClaims, error) {
	parts := strings.Split(token, ".")
	if len(parts) != 3 || len(token) > 4096 {
		return nil, invalidPoolSession()
	}
	var header struct {
		Algorithm string `json:"alg"`
		Type      string `json:"typ"`
		KeyID     string `json:"kid"`
	}
	claims := new(PoolClaims)
	signature, err := base64.RawURLEncoding.DecodeString(parts[2])
	if err != nil || len(signature) != 64 || !decodePoolPart(parts[0], &header) || header.Algorithm != "ES256" || header.Type != "at+jwt" {
		return nil, invalidPoolSession()
	}
	key, err := v.key(ctx, header.KeyID)
	if err != nil {
		return nil, err
	}
	digest := sha256.Sum256([]byte(parts[0] + "." + parts[1]))
	if key == nil || !ecdsa.Verify(key, digest[:], new(big.Int).SetBytes(signature[:32]), new(big.Int).SetBytes(signature[32:])) {
		return nil, invalidPoolSession()
	}
	if !decodePoolPart(parts[1], claims) || claims.Issuer != v.issuer || claims.Pool != v.pool.name || claims.UserID == "" || claims.SessionID == "" || claims.ExpiresAt <= time.Now().Unix() || claims.ExpiresAt-claims.IssuedAt > poolMaxTokenSeconds {
		return nil, invalidPoolSession()
	}
	return claims, nil
}

func (v *PoolVerifier) key(ctx context.Context, id string) (*ecdsa.PublicKey, error) {
	v.mu.RLock()
	key, askedAt := v.keys[id], v.askedAt
	v.mu.RUnlock()
	if key != nil || time.Since(askedAt) < poolKeyRefreshInterval {
		return key, nil
	}
	v.keysTurn.Lock()
	defer v.keysTurn.Unlock()
	v.mu.RLock()
	key, again := v.keys[id], v.askedAt
	v.mu.RUnlock()
	if key != nil || again != askedAt {
		return key, nil
	}
	if err := v.loadKeys(ctx); err != nil {
		return nil, err
	}
	v.mu.Lock()
	defer v.mu.Unlock()
	v.askedAt = time.Now()
	return v.keys[id], nil
}

func (v *PoolVerifier) loadKeys(ctx context.Context) error {
	published, err := v.pool.PublicKeys(ctx)
	if err != nil {
		return err
	}
	keys := make(map[string]*ecdsa.PublicKey, len(published))
	for _, item := range published {
		x, errX := base64.RawURLEncoding.DecodeString(item.X)
		y, errY := base64.RawURLEncoding.DecodeString(item.Y)
		if errX != nil || errY != nil || item.Curve != "P-256" {
			continue
		}
		key := &ecdsa.PublicKey{Curve: elliptic.P256(), X: new(big.Int).SetBytes(x), Y: new(big.Int).SetBytes(y)}
		if _, err := key.ECDH(); err == nil {
			keys[item.KeyID] = key
		}
	}
	v.mu.Lock()
	v.keys, v.keysAt = keys, time.Now()
	v.mu.Unlock()
	return nil
}

func (v *PoolVerifier) restart(ctx context.Context) error {
	asked := time.Now()
	page, err := v.pool.Revocations(ctx, nil, 0)
	if err != nil {
		return err
	}
	v.apply(page, asked)
	return v.drain(ctx, page)
}

func (v *PoolVerifier) drain(ctx context.Context, page *PoolRevocationPage) error {
	for len(page.Items) >= 1000 {
		asked := time.Now()
		next, err := v.pool.Revocations(ctx, &page.Cursor, 0)
		if err != nil {
			return err
		}
		v.apply(next, asked)
		page = next
	}
	return nil
}

func (v *PoolVerifier) apply(page *PoolRevocationPage, asked time.Time) {
	now := time.Now()
	v.mu.Lock()
	for _, item := range page.Items {
		v.revoked[item.SessionID] = now.Add(poolRevocationMemory)
	}
	for id, until := range v.revoked {
		if until.Before(now) {
			delete(v.revoked, id)
		}
	}
	v.cursor = page.Cursor
	if page.Reset {
		v.keysAt = time.Time{}
	}
	if len(page.Items) < 1000 {
		v.fresh = asked
	}
	v.mu.Unlock()
	if v.opts.OnRevoked != nil {
		for _, item := range page.Items {
			v.opts.OnRevoked(item)
		}
	}
}

func (v *PoolVerifier) follow(ctx context.Context) {
	defer close(v.done)
	pause := time.Duration(0)
	for ctx.Err() == nil {
		if pause > 0 {
			select {
			case <-ctx.Done():
				return
			case <-time.After(pause):
			}
		}
		asked := time.Now()
		cursor := v.cursor
		limited, cancel := context.WithTimeout(ctx, time.Duration(v.opts.PollSeconds)*time.Second+5*time.Second)
		page, err := v.pool.Revocations(limited, &cursor, v.opts.PollSeconds)
		cancel()
		if err != nil {
			v.mu.Lock()
			v.keysAt = time.Time{}
			v.mu.Unlock()
			pause = min(max(2*pause, 200*time.Millisecond), 5*time.Second)
			continue
		}
		pause = 0
		v.apply(page, asked)
		v.mu.RLock()
		old := time.Since(v.keysAt) > poolKeyLifetime
		v.mu.RUnlock()
		if old {
			limited, cancel := context.WithTimeout(ctx, 10*time.Second)
			_ = v.loadKeys(limited)
			cancel()
		}
	}
}

func decodePoolPart(part string, out any) bool {
	raw, err := base64.RawURLEncoding.DecodeString(part)
	return err == nil && json.Unmarshal(raw, out) == nil
}

func invalidPoolSession() *SdkError {
	return NewSdkError(KindHTTP, CodeInvalidSession, "The session has ended or the token is not valid. Sign in again.", 401, nil)
}
