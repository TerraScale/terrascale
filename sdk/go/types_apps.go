package terrascale

import (
	"bytes"
	"compress/gzip"
)

const (
	MaxAppPackageBytes        = 1 << 20
	MaxAppComponentBytes      = 4 * MaxAppPackageBytes
	AppCompressThresholdBytes = 32768
)

var wasmMagic = []byte{0x00, 'a', 's', 'm'}

type AppDatabase struct {
	Name     string `json:"name"`
	ID       string `json:"id"`
	ReadOnly bool   `json:"readOnly"`
}

type AppRelease struct {
	Version   string       `json:"version"`
	CreatedAt string       `json:"createdAt"`
	Bytes     int          `json:"bytes"`
	Database  *AppDatabase `json:"database,omitempty"`
}

type HostedAppInfo struct {
	ProjectID string       `json:"projectId"`
	Name      string       `json:"name"`
	URL       string       `json:"url"`
	Version   string       `json:"version"`
	UpdatedAt string       `json:"updatedAt"`
	Releases  []AppRelease `json:"releases"`
}

type HostedAppList struct {
	Items []HostedAppInfo `json:"items"`
}

type DeployAppRequest struct {
	Component       []byte `json:"component"`
	ExpectedVersion string `json:"expectedVersion,omitempty"`
	Database        string `json:"database,omitempty"`
	ReadOnly        bool   `json:"readOnly,omitempty"`
	CreateOnly      bool   `json:"createOnly,omitempty"`
}

func (r DeployAppRequest) Compressed() DeployAppRequest {
	n := len(r.Component)
	if n <= AppCompressThresholdBytes || n > MaxAppComponentBytes || !bytes.HasPrefix(r.Component, wasmMagic) {
		return r
	}
	level := gzip.BestSpeed
	if n > 2*MaxAppPackageBytes {
		level = gzip.DefaultCompression
	}
	packed := gzipAppComponent(r.Component, level)
	if len(packed) > MaxAppPackageBytes {
		packed = gzipAppComponent(r.Component, gzip.BestCompression)
	}
	if len(packed) > 0 && len(packed) < n {
		r.Component = packed
	}
	return r
}

func gzipAppComponent(data []byte, level int) []byte {
	var buf bytes.Buffer
	zw, err := gzip.NewWriterLevel(&buf, level)
	if err != nil {
		return nil
	}
	if _, err := zw.Write(data); err != nil {
		_ = zw.Close()
		return nil
	}
	if err := zw.Close(); err != nil {
		return nil
	}
	return buf.Bytes()
}

type RollbackAppRequest struct {
	Version         string `json:"version,omitempty"`
	ExpectedVersion string `json:"expectedVersion,omitempty"`
}

type InvokeAppRequest struct {
	Path            string `json:"path"`
	Body            string `json:"body"`
	ExpectedVersion string `json:"expectedVersion,omitempty"`
}

type InvokeAppResponse struct {
	Status  int    `json:"status"`
	Body    string `json:"body"`
	Format  string `json:"format"`
	Version string `json:"version"`
}

type AddAppDomainRequest struct {
	Host string `json:"host"`
	Path string `json:"path"`
	App  string `json:"app"`
}

type DeployContainerRequest struct {
	Image           string `json:"image"`
	ExpectedVersion int64  `json:"expectedVersion"`
}

type RollbackContainerRequest struct {
	ExpectedVersion int64  `json:"expectedVersion"`
	ToVersion       *int64 `json:"toVersion,omitempty"`
}
