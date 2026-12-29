package terrascale

import (
	"context"
	"math"
	"net/http"
	"time"
)

const FileLinkMaxLifetime = time.Hour

type DownloadLinkOptions struct {
	ExpiresIn time.Duration
}

type UploadLinkOptions struct {
	ExpiresIn   time.Duration
	ContentType string
	MaxBytes    int64
	CreateOnly  bool
}

type FileLink struct {
	URL       string            `json:"url"`
	Method    string            `json:"method"`
	Headers   map[string]string `json:"headers"`
	ExpiresAt string            `json:"expiresAt"`
}

type CopyObjectOptions struct {
	SourceBucket  string
	IfMatch       string
	IfNoneMatch   string
	TargetIfMatch string
}

type fileLinkBody struct {
	Method      string `json:"method"`
	Key         string `json:"key"`
	ExpiresIn   int64  `json:"expiresIn,omitempty"`
	ContentType string `json:"contentType,omitempty"`
	MaxBytes    int64  `json:"maxBytes,omitempty"`
	CreateOnly  bool   `json:"createOnly,omitempty"`
}

type copyObjectBody struct {
	SourceKey     string `json:"sourceKey"`
	Key           string `json:"key"`
	SourceBucket  string `json:"sourceBucket,omitempty"`
	IfMatch       string `json:"ifMatch,omitempty"`
	IfNoneMatch   string `json:"ifNoneMatch,omitempty"`
	TargetIfMatch string `json:"targetIfMatch,omitempty"`
}

func (b *BucketHandle) DownloadLink(ctx context.Context, key string, opts *DownloadLinkOptions) (*FileLink, error) {
	body := fileLinkBody{Method: http.MethodGet, Key: key}
	if opts == nil {
		return b.link(ctx, body, 0)
	}
	return b.link(ctx, body, opts.ExpiresIn)
}

func (b *BucketHandle) UploadLink(ctx context.Context, key string, opts *UploadLinkOptions) (*FileLink, error) {
	body := fileLinkBody{Method: http.MethodPut, Key: key}
	if opts == nil {
		return b.link(ctx, body, 0)
	}
	body.ContentType = opts.ContentType
	body.MaxBytes = opts.MaxBytes
	body.CreateOnly = opts.CreateOnly
	return b.link(ctx, body, opts.ExpiresIn)
}

func (b *BucketHandle) link(ctx context.Context, body fileLinkBody, lifetime time.Duration) (*FileLink, error) {
	if lifetime < 0 || lifetime > FileLinkMaxLifetime {
		return nil, validationError("ExpiresIn must be between 1 second and 1 hour.")
	}
	body.ExpiresIn = int64(math.Ceil(lifetime.Seconds()))
	path, err := b.files.bucketsPath(b.name, "links")
	if err != nil {
		return nil, err
	}
	return fetchJSON[FileLink](ctx, b.files.t, &call{method: http.MethodPost, path: path, json: body, files: true})
}

func (b *BucketHandle) Copy(ctx context.Context, sourceKey, key string, opts *CopyObjectOptions) (*ObjectInfo, error) {
	body := copyObjectBody{SourceKey: sourceKey, Key: key}
	if opts != nil {
		body.SourceBucket = opts.SourceBucket
		body.IfMatch = opts.IfMatch
		body.IfNoneMatch = opts.IfNoneMatch
		body.TargetIfMatch = opts.TargetIfMatch
	}
	path, err := b.files.bucketsPath(b.name, "copy")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ObjectInfo](ctx, b.files.t, &call{method: http.MethodPost, path: path, json: body, long: true, files: true})
}
