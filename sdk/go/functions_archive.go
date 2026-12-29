package terrascale

import (
	"archive/tar"
	"bytes"
	"encoding/binary"
	"slices"
	"strconv"
	"strings"
	"time"
	"unicode"
)

const (
	MaxFunctionSourceFiles  = 2000
	MaxFunctionArchiveBytes = 10 << 20
	zstdMaxRawBlockBytes    = 128 << 10
)

var zstdFrameMagic = [4]byte{0x28, 0xB5, 0x2F, 0xFD}

func ValidateFunctionSourcePaths(files []FunctionSourceEntry) error {
	if len(files) == 0 {
		return validationError("Add at least one source file.")
	}
	if len(files) > MaxFunctionSourceFiles {
		return validationError("A function can have at most " + strconv.Itoa(MaxFunctionSourceFiles) + " source files.")
	}
	seen := make(map[string]struct{}, len(files))
	for _, file := range files {
		if problem := functionSourcePathProblem(file.Path); problem != "" {
			return validationError(problem)
		}
		if _, dup := seen[file.Path]; dup {
			return validationError(file.Path + " is listed twice.")
		}
		seen[file.Path] = struct{}{}
	}
	return nil
}

func functionSourcePathProblem(p string) string {
	if len(p) == 0 || len(p) > 256 {
		return "A source path has 1 to 256 characters."
	}
	if strings.HasPrefix(p, "/") || strings.Contains(p, "\\") || strings.Contains(p, "//") || strings.HasSuffix(p, "/") {
		return p + " must be a relative path with / between folders."
	}
	for _, seg := range strings.Split(p, "/") {
		if seg == "." || seg == ".." || hasDisallowedSourceChar(seg) {
			return p + " contains a folder or file name that is not allowed."
		}
	}
	return ""
}

func hasDisallowedSourceChar(seg string) bool {
	for _, r := range seg {
		if unicode.IsControl(r) {
			return true
		}
		switch r {
		case ':', '*', '?', '"', '<', '>', '|':
			return true
		}
	}
	return false
}

func PackFunctionSourceTar(files []FunctionSourceEntry) ([]byte, error) {
	if err := ValidateFunctionSourcePaths(files); err != nil {
		return nil, err
	}
	sorted := make([]FunctionSourceEntry, len(files))
	copy(sorted, files)
	slices.SortFunc(sorted, func(a, b FunctionSourceEntry) int {
		return strings.Compare(a.Path, b.Path)
	})
	epoch := time.Unix(0, 0).UTC()
	var buf bytes.Buffer
	tw := tar.NewWriter(&buf)
	for _, file := range sorted {
		data := []byte(file.Text)
		hdr := &tar.Header{
			Typeflag: tar.TypeReg,
			Name:     file.Path,
			Size:     int64(len(data)),
			Mode:     0o644,
			Uid:      0,
			Gid:      0,
			ModTime:  epoch,
			Format:   tar.FormatPAX,
		}
		if err := tw.WriteHeader(hdr); err != nil {
			_ = tw.Close()
			return nil, invalidRequestError("Failed to write tar header: "+err.Error(), err)
		}
		if _, err := tw.Write(data); err != nil {
			_ = tw.Close()
			return nil, invalidRequestError("Failed to write tar entry: "+err.Error(), err)
		}
	}
	if err := tw.Close(); err != nil {
		return nil, invalidRequestError("Failed to finalize tar archive: "+err.Error(), err)
	}
	return buf.Bytes(), nil
}

func PackFunctionSourceArchive(files []FunctionSourceEntry) ([]byte, error) {
	raw, err := PackFunctionSourceTar(files)
	if err != nil {
		return nil, err
	}
	frame := encodeZstdRawFrame(raw)
	if len(frame) > MaxFunctionArchiveBytes {
		return nil, validationError("The sources exceed the 10 MiB archive limit.")
	}
	return frame, nil
}

func PackFunctionSourceArchiveWithCompressor(files []FunctionSourceEntry, compressor func([]byte) ([]byte, error)) ([]byte, error) {
	if compressor == nil {
		return nil, validationError("compressor must not be nil.")
	}
	raw, err := PackFunctionSourceTar(files)
	if err != nil {
		return nil, err
	}
	compressed, err := compressor(raw)
	if err != nil {
		return nil, err
	}
	if len(compressed) > MaxFunctionArchiveBytes {
		return nil, validationError("The sources exceed the 10 MiB archive limit.")
	}
	return compressed, nil
}

func encodeZstdRawFrame(data []byte) []byte {
	n := uint64(len(data))
	blocks := (len(data) + zstdMaxRawBlockBytes - 1) / zstdMaxRawBlockBytes
	if blocks == 0 {
		blocks = 1
	}
	out := make([]byte, 0, 4+9+len(data)+blocks*3)
	out = append(out, zstdFrameMagic[:]...)
	switch {
	case n <= 255:
		out = append(out, 0x20, byte(n))
	case n <= 65791:
		v := uint16(n - 256)
		out = append(out, 0x60, byte(v), byte(v>>8))
	case n <= 0xFFFFFFFF:
		var fcs [4]byte
		binary.LittleEndian.PutUint32(fcs[:], uint32(n))
		out = append(out, 0xA0)
		out = append(out, fcs[:]...)
	default:
		var fcs [8]byte
		binary.LittleEndian.PutUint64(fcs[:], n)
		out = append(out, 0xE0)
		out = append(out, fcs[:]...)
	}
	if len(data) == 0 {
		out = append(out, 1, 0, 0)
		return out
	}
	for offset := 0; offset < len(data); offset += zstdMaxRawBlockBytes {
		end := min(offset+zstdMaxRawBlockBytes, len(data))
		chunk := data[offset:end]
		last := uint32(0)
		if end == len(data) {
			last = 1
		}
		hdr := uint32(len(chunk))<<3 | last
		out = append(out, byte(hdr), byte(hdr>>8), byte(hdr>>16))
		out = append(out, chunk...)
	}
	return out
}
