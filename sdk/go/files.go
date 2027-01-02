package terrascale

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"hash"
	"io"
	"mime"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
)

const (
	DispositionInline     = "inline"
	DispositionAttachment = "attachment"
	IfNoneMatchAny        = "*"
	CodeChecksumMismatch  = "checksum_mismatch"
)

const (
	textContentType   = "text/plain;charset=utf-8"
	maxSafeInteger    = 1<<53 - 1
	maxBodyPresize    = 64 << 20
	defaultObjectType = "application/octet-stream"
)

var (
	canonIfMatch       = http.CanonicalHeaderKey("If-Match")
	canonRange         = http.CanonicalHeaderKey("Range")
	canonContentType   = http.CanonicalHeaderKey("Content-Type")
	canonContentLength = http.CanonicalHeaderKey("Content-Length")
	canonContentRange  = http.CanonicalHeaderKey("Content-Range")
	canonETag          = http.CanonicalHeaderKey("ETag")
	canonLastModified  = http.CanonicalHeaderKey("Last-Modified")
)

type ListObjectsOptions struct {
	Limit  *int
	Cursor string
	Prefix string
}

func (o *ListObjectsOptions) query() *queryParams {
	q := &queryParams{}
	if o == nil {
		return q
	}
	q.addInt("limit", o.Limit)
	q.add("cursor", o.Cursor)
	q.add("prefix", o.Prefix)
	return q
}

type PutObjectOptions struct {
	ContentType string
	IfNoneMatch string
	IfMatch     string
	Size        int64
	OnProgress  func(transferred, total int64)
}

type ByteRange struct {
	Spec   string
	Start  *int64
	End    *int64
	Suffix *int64
}

func RangeSpec(spec string) *ByteRange {
	return &ByteRange{Spec: spec}
}

func RangeFrom(start int64) *ByteRange {
	return &ByteRange{Start: &start}
}

func RangeBetween(start, end int64) *ByteRange {
	return &ByteRange{Start: &start, End: &end}
}

func RangeSuffix(n int64) *ByteRange {
	return &ByteRange{Suffix: &n}
}

func (r *ByteRange) header() (string, error) {
	if r.Spec != "" {
		if strings.HasPrefix(r.Spec, "bytes=") {
			return r.Spec, nil
		}
		return "bytes=" + r.Spec, nil
	}
	if r.Suffix != nil {
		if *r.Suffix < 0 {
			return "", validationError("ByteRange.Suffix must not be negative.")
		}
		return "bytes=-" + strconv.FormatInt(*r.Suffix, 10), nil
	}
	if r.Start == nil {
		return "", validationError("ByteRange must set Spec, Start or Suffix.")
	}
	if *r.Start < 0 {
		return "", validationError("ByteRange.Start must not be negative.")
	}
	if r.End != nil {
		if *r.End < 0 {
			return "", validationError("ByteRange.End must not be negative.")
		}
		if *r.End < *r.Start {
			return "", validationError("ByteRange.End must not be less than Start.")
		}
	}
	b := make([]byte, 0, 32)
	b = append(b, "bytes="...)
	b = strconv.AppendInt(b, *r.Start, 10)
	b = append(b, '-')
	if r.End != nil {
		b = strconv.AppendInt(b, *r.End, 10)
	}
	return string(b), nil
}

type GetObjectOptions struct {
	IfNoneMatch  string
	IfMatch      string
	Range        *ByteRange
	Disposition  string
	VerifySHA256 bool
	OnProgress   func(transferred, total int64)
}

type HeadObjectOptions struct {
	IfNoneMatch string
	IfMatch     string
}

type FilesClient struct {
	t         *transport
	projectID string
	tenantID  string
}

func (c *Client) Files(projectID string) *FilesClient {
	return &FilesClient{t: c.t, projectID: projectID}
}

func (f *FilesClient) ForTenant(tenantID string) (*FilesClient, error) {
	if !isTenantID(tenantID) {
		return nil, validationError("Tenant ID must be 32 lowercase hexadecimal characters.")
	}
	scoped := *f
	scoped.tenantID = tenantID
	return &scoped, nil
}

func (f *FilesClient) ProjectID() string {
	return f.projectID
}

func (f *FilesClient) ProjectInferred() bool {
	return f.projectID == ""
}

func (f *FilesClient) Bucket(name string) *BucketHandle {
	return &BucketHandle{files: f, name: name}
}

func (f *FilesClient) bucketsPath(rest ...string) (string, error) {
	segments := make([]string, 0, len(rest)+3)
	if f.tenantID != "" {
		segments = append(segments, "tenants", f.tenantID)
	}
	segments = append(segments, "buckets")
	segments = append(segments, rest...)
	return scopedPath(f.projectID, segments...)
}

func (f *FilesClient) objectPath(bucket, key string) (string, error) {
	base, err := f.bucketsPath(bucket, "objects")
	if err != nil {
		return "", err
	}
	encoded, err := keyPath(key)
	if err != nil {
		return "", err
	}
	return base + "/" + encoded, nil
}

func pageQueryOf(opts *PageOptions) *queryParams {
	q := &queryParams{}
	opts.apply(q)
	return q
}

func (f *FilesClient) ListBuckets(ctx context.Context, opts *PageOptions) ([]BucketInfo, error) {
	path, err := f.bucketsPath()
	if err != nil {
		return nil, err
	}
	return fetchItems[BucketInfo](ctx, f.t, &call{method: http.MethodGet, path: path, query: pageQueryOf(opts), files: true})
}

func (f *FilesClient) ListBucketsPage(ctx context.Context, opts *PageOptions) (*Page[BucketInfo], error) {
	path, err := f.bucketsPath()
	if err != nil {
		return nil, err
	}
	return fetchPage[BucketInfo](ctx, f.t, &call{method: http.MethodGet, path: path, query: pageQueryOf(opts), files: true}, "items")
}

type createBucketBody struct {
	Name string `json:"name"`
}

func (f *FilesClient) CreateBucket(ctx context.Context, name string) (*BucketInfo, error) {
	path, err := f.bucketsPath()
	if err != nil {
		return nil, err
	}
	return fetchJSON[BucketInfo](ctx, f.t, &call{method: http.MethodPost, path: path, json: createBucketBody{Name: name}, files: true})
}

func (f *FilesClient) DeleteBucket(ctx context.Context, name string) (*DeletedResponse, error) {
	path, err := f.bucketsPath(name)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, f.t, &call{method: http.MethodDelete, path: path, idem: true, files: true})
}

func (f *FilesClient) ListObjects(ctx context.Context, bucket string, opts *ListObjectsOptions) ([]ObjectInfo, error) {
	path, err := f.bucketsPath(bucket, "objects")
	if err != nil {
		return nil, err
	}
	return fetchItems[ObjectInfo](ctx, f.t, &call{method: http.MethodGet, path: path, query: opts.query(), files: true})
}

func (f *FilesClient) ListObjectsPage(ctx context.Context, bucket string, opts *ListObjectsOptions) (*Page[ObjectInfo], error) {
	path, err := f.bucketsPath(bucket, "objects")
	if err != nil {
		return nil, err
	}
	return fetchPage[ObjectInfo](ctx, f.t, &call{method: http.MethodGet, path: path, query: opts.query(), files: true}, "items")
}

func (f *FilesClient) PutObject(ctx context.Context, bucket, key string, body io.Reader, opts *PutObjectOptions) (*ObjectInfo, error) {
	return f.putObject(ctx, bucket, key, body, "", -1, opts)
}

func (f *FilesClient) PutObjectBytes(ctx context.Context, bucket, key string, data []byte, opts *PutObjectOptions) (*ObjectInfo, error) {
	return f.putObject(ctx, bucket, key, bytes.NewReader(data), "", int64(len(data)), opts)
}

func (f *FilesClient) PutObjectString(ctx context.Context, bucket, key, text string, opts *PutObjectOptions) (*ObjectInfo, error) {
	return f.putObject(ctx, bucket, key, strings.NewReader(text), textContentType, int64(len(text)), opts)
}

type progressReader struct {
	r           io.Reader
	total       int64
	transferred int64
	onProgress  func(transferred, total int64)
}

func (p *progressReader) Read(buf []byte) (int, error) {
	n, err := p.r.Read(buf)
	if n > 0 {
		p.transferred += int64(n)
		p.onProgress(p.transferred, p.total)
	}
	return n, err
}

func (f *FilesClient) putObject(ctx context.Context, bucket, key string, body io.Reader, inferred string, knownSize int64, opts *PutObjectOptions) (*ObjectInfo, error) {
	path, err := f.objectPath(bucket, key)
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodPut, path: path, contentType: inferred, idem: true, long: true, files: true}
	var onProgress func(transferred, total int64)
	total := knownSize
	if opts != nil {
		if opts.ContentType != "" {
			if _, _, parseErr := mime.ParseMediaType(opts.ContentType); parseErr != nil {
				return nil, validationError("Invalid PutObjectOptions.ContentType: " + parseErr.Error())
			}
			c.contentType = opts.ContentType
		}
		if opts.IfNoneMatch != "" {
			if opts.IfNoneMatch != IfNoneMatchAny {
				return nil, validationError("PutObjectOptions.IfNoneMatch only supports \"*\".")
			}
			c.headers = http.Header{canonIfNoneMatch: []string{IfNoneMatchAny}}
			c.idem = false
		}
		if opts.IfMatch != "" {
			if c.headers == nil {
				c.headers = make(http.Header, 1)
			}
			c.headers[canonIfMatch] = []string{opts.IfMatch}
			c.idem = false
		}
		if opts.Size > 0 {
			c.contentLength = opts.Size
			total = opts.Size
		}
		onProgress = opts.OnProgress
	}
	if body == nil {
		body = http.NoBody
	}
	if onProgress != nil {
		body = &progressReader{r: body, total: total, onProgress: onProgress}
	}
	c.body = body
	return fetchJSON[ObjectInfo](ctx, f.t, c)
}

func (f *FilesClient) GetObject(ctx context.Context, bucket, key string, opts *GetObjectOptions) (*DownloadedObject, error) {
	path, err := f.objectPath(bucket, key)
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodGet, path: path, allow: notModifiedOnly, long: true, files: true}
	if opts != nil {
		if opts.Disposition != "" {
			c.query = &queryParams{}
			c.query.add("disposition", opts.Disposition)
		}
		if opts.IfNoneMatch != "" || opts.IfMatch != "" || opts.Range != nil {
			c.headers = make(http.Header, 3)
			if opts.IfMatch != "" {
				c.headers[canonIfMatch] = []string{opts.IfMatch}
			}
			if opts.IfNoneMatch != "" {
				c.headers[canonIfNoneMatch] = []string{opts.IfNoneMatch}
			}
			if opts.Range != nil {
				value, err := opts.Range.header()
				if err != nil {
					return nil, err
				}
				c.headers[canonRange] = []string{value}
			}
		}
	}
	resp, err := f.t.stream(ctx, c)
	if err != nil {
		return nil, err
	}
	return newDownloadedObject(key, resp, opts)
}

var notModifiedOnly = []int{http.StatusNotModified}

func (f *FilesClient) HeadObject(ctx context.Context, bucket, key string, opts *HeadObjectOptions) (*ObjectMetadata, error) {
	path, err := f.objectPath(bucket, key)
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodHead, path: path, allow: notModifiedOnly, files: true}
	if opts != nil {
		c.headers = make(http.Header, 2)
		if opts.IfNoneMatch != "" {
			c.headers[canonIfNoneMatch] = []string{opts.IfNoneMatch}
		}
		if opts.IfMatch != "" {
			c.headers[canonIfMatch] = []string{opts.IfMatch}
		}
	}
	resp, err := f.t.stream(ctx, c)
	if err != nil {
		return nil, err
	}
	resp.Body.Close()
	h := resp.Header
	return &ObjectMetadata{
		Key:                key,
		Status:             resp.StatusCode,
		NotModified:        resp.StatusCode == http.StatusNotModified,
		ContentType:        headerValue(h, canonContentType),
		ContentLength:      parseLength(headerValue(h, canonContentLength)),
		ContentDisposition: headerValue(h, canonContentDisposition),
		ETag:               headerValue(h, canonETag),
		LastModified:       headerValue(h, canonLastModified),
		SHA256:             headerValue(h, canonSHA256),
		Header:             h,
	}, nil
}

func (f *FilesClient) DeleteObject(ctx context.Context, bucket, key string) (*DeletedResponse, error) {
	path, err := f.objectPath(bucket, key)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, f.t, &call{method: http.MethodDelete, path: path, idem: true, files: true})
}

type BucketHandle struct {
	files *FilesClient
	name  string
}

func (b *BucketHandle) ProjectID() string {
	return b.files.projectID
}

func (b *BucketHandle) Name() string {
	return b.name
}

func (b *BucketHandle) List(ctx context.Context, opts *ListObjectsOptions) ([]ObjectInfo, error) {
	return b.files.ListObjects(ctx, b.name, opts)
}

func (b *BucketHandle) ListPage(ctx context.Context, opts *ListObjectsOptions) (*Page[ObjectInfo], error) {
	return b.files.ListObjectsPage(ctx, b.name, opts)
}

func (b *BucketHandle) Put(ctx context.Context, key string, body io.Reader, opts *PutObjectOptions) (*ObjectInfo, error) {
	return b.files.PutObject(ctx, b.name, key, body, opts)
}

func (b *BucketHandle) PutBytes(ctx context.Context, key string, data []byte, opts *PutObjectOptions) (*ObjectInfo, error) {
	return b.files.PutObjectBytes(ctx, b.name, key, data, opts)
}

func (b *BucketHandle) PutString(ctx context.Context, key, text string, opts *PutObjectOptions) (*ObjectInfo, error) {
	return b.files.PutObjectString(ctx, b.name, key, text, opts)
}

func (b *BucketHandle) Get(ctx context.Context, key string, opts *GetObjectOptions) (*DownloadedObject, error) {
	return b.files.GetObject(ctx, b.name, key, opts)
}

func (b *BucketHandle) Head(ctx context.Context, key string, opts *HeadObjectOptions) (*ObjectMetadata, error) {
	return b.files.HeadObject(ctx, b.name, key, opts)
}

func (b *BucketHandle) Delete(ctx context.Context, key string) (*DeletedResponse, error) {
	return b.files.DeleteObject(ctx, b.name, key)
}

func (b *BucketHandle) Drop(ctx context.Context) (*DeletedResponse, error) {
	return b.files.DeleteBucket(ctx, b.name)
}

type DownloadedObject struct {
	Key           string
	Status        int
	NotModified   bool
	Partial       bool
	ContentType   string
	ContentLength int64
	ContentRange  string
	FileName      string
	ETag          string
	LastModified  string
	SHA256        string
	Header        http.Header
	Body          io.ReadCloser
}

func parseContentDispositionFileName(header string) string {
	if header == "" {
		return ""
	}
	_, params, err := mime.ParseMediaType(header)
	if err != nil {
		return ""
	}
	return params["filename"]
}

func newDownloadedObject(key string, resp *http.Response, opts *GetObjectOptions) (*DownloadedObject, error) {
	h := resp.Header
	contentType := headerValue(h, canonContentType)
	if contentType == "" {
		if _, present := h[canonContentType]; !present {
			contentType = defaultObjectType
		}
	}
	obj := &DownloadedObject{
		Key:           key,
		Status:        resp.StatusCode,
		NotModified:   resp.StatusCode == http.StatusNotModified,
		Partial:       resp.StatusCode == http.StatusPartialContent,
		ContentType:   contentType,
		ContentLength: parseLength(headerValue(h, canonContentLength)),
		ContentRange:  headerValue(h, canonContentRange),
		FileName:      parseContentDispositionFileName(headerValue(h, canonContentDisposition)),
		ETag:          headerValue(h, canonETag),
		LastModified:  headerValue(h, canonLastModified),
		SHA256:        headerValue(h, canonSHA256),
		Header:        h,
	}
	verify := opts != nil && opts.VerifySHA256 && !obj.NotModified && !obj.Partial && strings.TrimSpace(obj.SHA256) != ""
	var onProgress func(transferred, total int64)
	if opts != nil {
		onProgress = opts.OnProgress
	}
	if obj.NotModified || isEmptyBody(resp.Body) {
		if resp.Body != nil {
			resp.Body.Close()
		}
		if verify {
			emptySum := sha256.Sum256(nil)
			if !strings.EqualFold(hex.EncodeToString(emptySum[:]), strings.TrimSpace(obj.SHA256)) {
				return nil, NewSdkError(KindParse, CodeChecksumMismatch, "Downloaded object SHA-256 digest did not match X-TerraScale-Sha256.", obj.Status, nil)
			}
		}
		obj.Body = http.NoBody
		return obj, nil
	}
	ob := &objectBody{
		src:        resp.Body,
		status:     obj.Status,
		onProgress: onProgress,
		total:      obj.ContentLength,
	}
	if verify {
		ob.hasher = sha256.New()
		ob.expectedSHA = strings.TrimSpace(obj.SHA256)
	}
	obj.Body = ob
	return obj, nil
}

func isEmptyBody(body io.ReadCloser) bool {
	if body == nil || body == http.NoBody {
		return true
	}
	if sb, ok := body.(*streamBody); ok {
		return sb.ReadCloser == http.NoBody
	}
	return false
}

var errBodyConsumed = errors.New("terrascale: object body has already been read or closed")

func (o *DownloadedObject) Bytes() ([]byte, error) {
	if o.Body == nil || o.Body == http.NoBody {
		return []byte{}, nil
	}
	if ob, ok := o.Body.(*objectBody); ok && ob.used.Load() {
		return nil, networkError(errBodyConsumed)
	}
	data, err := readAllSized(o.Body, o.ContentLength)
	o.Body.Close()
	if err != nil {
		if sdkErr, ok := AsSdkError(err); ok {
			return nil, sdkErr
		}
		return nil, networkError(err)
	}
	return data, nil
}

func (o *DownloadedObject) Text() (string, error) {
	data, err := o.Bytes()
	if err != nil {
		return "", err
	}
	if len(data) >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF {
		data = data[3:]
	}
	return decodeUTF8Lossy(data), nil
}

func (o *DownloadedObject) Close() error {
	if o.Body == nil {
		return nil
	}
	return o.Body.Close()
}

type objectBody struct {
	src         io.ReadCloser
	mu          sync.Mutex
	done        error
	used        atomic.Bool
	hasher      hash.Hash
	expectedSHA string
	status      int
	onProgress  func(transferred, total int64)
	transferred int64
	total       int64
}

func (b *objectBody) finished() error {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.done
}

func (b *objectBody) finish(err error) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.done != nil {
		return false
	}
	b.done = err
	return true
}

func (b *objectBody) Read(p []byte) (int, error) {
	b.used.Store(true)
	if done := b.finished(); done != nil {
		return 0, done
	}
	n, err := b.src.Read(p)
	var progressFn func(transferred, total int64)
	var transferred, total int64
	if n > 0 || (err == io.EOF && b.hasher != nil) {
		b.mu.Lock()
		if n > 0 {
			if b.hasher != nil {
				b.hasher.Write(p[:n])
			}
			b.transferred += int64(n)
			if b.onProgress != nil {
				progressFn = b.onProgress
				transferred = b.transferred
				total = b.total
			}
		}
		if err == io.EOF && b.hasher != nil {
			got := hex.EncodeToString(b.hasher.Sum(nil))
			if !strings.EqualFold(got, b.expectedSHA) {
				err = NewSdkError(KindParse, CodeChecksumMismatch, "Downloaded object SHA-256 digest did not match X-TerraScale-Sha256.", b.status, nil)
			}
			b.hasher = nil
		}
		b.mu.Unlock()
	}
	if progressFn != nil {
		progressFn(transferred, total)
	}
	if err != nil {
		if err != io.EOF {
			if _, ok := AsSdkError(err); !ok {
				err = networkError(err)
			}
		}
		if b.finish(err) {
			b.src.Close()
		} else if err != io.EOF {
			err = b.finished()
		}
	}
	return n, err
}

func (b *objectBody) Close() error {
	b.used.Store(true)
	b.finish(networkError(errBodyConsumed))
	return b.src.Close()
}

func readAllSized(r io.Reader, hint int64) ([]byte, error) {
	size := int64(512)
	if hint >= 0 && hint < maxBodyPresize {
		size = hint + 1
	}
	b := make([]byte, 0, size)
	for {
		if len(b) == cap(b) {
			b = append(b, 0)[:len(b)]
		}
		n, err := r.Read(b[len(b):cap(b)])
		b = b[:len(b)+n]
		if err != nil {
			if err == io.EOF {
				return b, nil
			}
			return nil, err
		}
	}
}

func headerValue(h http.Header, canon string) string {
	values := h[canon]
	switch len(values) {
	case 0:
		return ""
	case 1:
		return values[0]
	}
	return strings.Join(values, ", ")
}

func parseLength(value string) int64 {
	value = strings.TrimSpace(value)
	if value == "" {
		return -1
	}
	n, err := strconv.ParseInt(value, 10, 64)
	if err != nil || n < 0 || n > maxSafeInteger {
		return -1
	}
	return n
}
