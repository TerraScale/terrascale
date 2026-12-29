package ts

type FileObject struct {
	Key         string `json:"key"`
	SizeBytes   int64  `json:"sizeBytes"`
	SHA256      string `json:"sha256"`
	ContentType string `json:"contentType"`
	ETag        string `json:"etag"`
	UpdatedAt   string `json:"updatedAt"`
}

type FileListPage struct {
	Items      []FileObject `json:"items"`
	NextCursor string       `json:"nextCursor,omitempty"`
}

type fileDeleteResult struct {
	Deleted bool `json:"deleted"`
}

type FileBucket struct {
	binding string
}

func Files(binding string) *FileBucket {
	return &FileBucket{binding: binding}
}

func (b *FileBucket) Binding() string {
	return b.binding
}

func (b *FileBucket) Put(key string, data []byte, contentType string) (*FileObject, error) {
	fields := map[string]any{
		"bucket": b.binding,
		"key":    key,
	}
	if contentType != "" {
		fields["contentType"] = contentType
	}
	obj, _, err := callHost[FileObject](ModuleFiles, withOp("put", fields), data)
	if err != nil {
		return nil, err
	}
	return &obj, nil
}

func (b *FileBucket) PutIfNoneMatch(key string, data []byte, contentType string) (*FileObject, error) {
	fields := map[string]any{
		"bucket":      b.binding,
		"key":         key,
		"ifNoneMatch": true,
	}
	if contentType != "" {
		fields["contentType"] = contentType
	}
	obj, _, err := callHost[FileObject](ModuleFiles, withOp("put", fields), data)
	if err != nil {
		return nil, err
	}
	return &obj, nil
}

func (b *FileBucket) Get(key string) (*FileObject, []byte, error) {
	fields := map[string]any{
		"bucket": b.binding,
		"key":    key,
	}
	obj, body, err := callHost[FileObject](ModuleFiles, withOp("get", fields), nil)
	if err != nil {
		return nil, nil, err
	}
	return &obj, body, nil
}

func (b *FileBucket) GetRange(key string, offset int64, length *int64) (*FileObject, []byte, error) {
	fields := map[string]any{
		"bucket": b.binding,
		"key":    key,
		"offset": offset,
	}
	if length != nil {
		fields["length"] = *length
	}
	obj, body, err := callHost[FileObject](ModuleFiles, withOp("get", fields), nil)
	if err != nil {
		return nil, nil, err
	}
	return &obj, body, nil
}

func (b *FileBucket) Head(key string) (*FileObject, error) {
	fields := map[string]any{
		"bucket": b.binding,
		"key":    key,
	}
	obj, _, err := callHostPtr[FileObject](ModuleFiles, withOp("head", fields), nil)
	return obj, err
}

func (b *FileBucket) List(prefix string, limit int, cursor string) (*FileListPage, error) {
	fields := map[string]any{
		"bucket": b.binding,
	}
	if prefix != "" {
		fields["prefix"] = prefix
	}
	if limit > 0 {
		fields["limit"] = limit
	}
	if cursor != "" {
		fields["cursor"] = cursor
	}
	page, _, err := callHost[FileListPage](ModuleFiles, withOp("list", fields), nil)
	if err != nil {
		return nil, err
	}
	return &page, nil
}

func (b *FileBucket) Delete(key string) (bool, error) {
	fields := map[string]any{
		"bucket": b.binding,
		"key":    key,
	}
	res, _, err := callHost[fileDeleteResult](ModuleFiles, withOp("delete", fields), nil)
	if err != nil {
		return false, err
	}
	return res.Deleted, nil
}
