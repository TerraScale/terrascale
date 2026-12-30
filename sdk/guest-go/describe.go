package ts

import (
	"encoding/json"
	"errors"
)

type LocalizedText struct {
	PtBR string `json:"pt-BR"`
	En   string `json:"en"`
}

func TextI18n(ptBR, en string) LocalizedText {
	return LocalizedText{PtBR: ptBR, En: en}
}

type MenuItem struct {
	ID         string        `json:"id"`
	Path       string        `json:"path"`
	Icon       string        `json:"icon,omitempty"`
	Order      int           `json:"order,omitempty"`
	Label      LocalizedText `json:"label"`
	Permission string        `json:"permission,omitempty"`
}

type PermissionDef struct {
	ID    string        `json:"id"`
	Label LocalizedText `json:"label"`
}

type ToolDef struct {
	Name        string        `json:"name"`
	Export      string        `json:"export"`
	Description LocalizedText `json:"description"`
	Input       any           `json:"input"`
	Permission  string        `json:"permission,omitempty"`
}

type AppDescription struct {
	Menu        []MenuItem      `json:"menu,omitempty"`
	Permissions []PermissionDef `json:"permissions,omitempty"`
	Tools       []ToolDef       `json:"tools,omitempty"`
}

type DescribeBuilder struct {
	desc AppDescription
}

func Describe() *DescribeBuilder {
	return &DescribeBuilder{}
}

func (b *DescribeBuilder) Menu(item MenuItem) *DescribeBuilder {
	b.desc.Menu = append(b.desc.Menu, item)
	return b
}

func (b *DescribeBuilder) Permission(id string, ptBR, en string) *DescribeBuilder {
	b.desc.Permissions = append(b.desc.Permissions, PermissionDef{
		ID:    id,
		Label: LocalizedText{PtBR: ptBR, En: en},
	})
	return b
}

func (b *DescribeBuilder) Tool(item ToolDef) *DescribeBuilder {
	b.desc.Tools = append(b.desc.Tools, item)
	return b
}

func (b *DescribeBuilder) Build() AppDescription {
	return b.desc
}

func HandleDescribe(fn func() (*DescribeBuilder, error)) int32 {
	return runTypedExport(func(_ Frame) (any, []byte, error) {
		if fn == nil {
			return AppDescription{}, nil, nil
		}
		builder, err := fn()
		if err != nil {
			return nil, nil, err
		}
		if builder == nil {
			return AppDescription{}, nil, nil
		}
		desc := builder.Build()
		encoded, err := json.Marshal(desc)
		if err != nil {
			return nil, nil, err
		}
		if len(encoded) > MaxDescribeBytes {
			return nil, nil, errors.New("describe_manifest exceeds 256 KiB limit")
		}
		return desc, nil, nil
	})
}
