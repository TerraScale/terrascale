package terrascale

type FieldSpec struct {
	Type           FieldType
	IsRequired     *bool
	IsUnique       *bool
	Ref            string
	RefCollection  string
	OnDeleteAction OnDeleteAction
	DefaultValue   *string
	IsSearchable   *bool
	MinValue       *float64
	MaxValue       *float64
	MinLen         *int
	MaxLen         *int
	Allowed        []string
}

type RelationSpec struct {
	TargetCollection string
	LocalField       string
	TargetField      string
	Many             *bool
}

type IndexSpec struct {
	Name   string
	Fields []string
	Unique *bool
}

type NamedField struct {
	Name string
	Spec FieldSpec
}

type NamedRelation struct {
	Name string
	Spec RelationSpec
}

type CollectionDef struct {
	Name        string
	Mode        CollectionMode
	Description string
	Fields      []NamedField
	Relations   []NamedRelation
	Indexes     []IndexSpec
}

func Text() FieldSpec { return FieldSpec{Type: FieldText} }

func Whole() FieldSpec { return FieldSpec{Type: FieldWhole} }

func Real() FieldSpec { return FieldSpec{Type: FieldReal} }

func BoolField() FieldSpec { return FieldSpec{Type: FieldBool} }

func DateTime() FieldSpec { return FieldSpec{Type: FieldDateTime} }

func JSONField() FieldSpec { return FieldSpec{Type: FieldJSON} }

func Ref(collection string) FieldSpec {
	return FieldSpec{Type: FieldRef, RefCollection: collection}
}

func (f FieldSpec) Required() FieldSpec {
	f.IsRequired = Bool(true)
	return f
}

func (f FieldSpec) Optional() FieldSpec {
	f.IsRequired = Bool(false)
	return f
}

func (f FieldSpec) Unique() FieldSpec {
	f.IsUnique = Bool(true)
	return f
}

func (f FieldSpec) Searchable() FieldSpec {
	f.IsSearchable = Bool(true)
	return f
}

func (f FieldSpec) Default(value string) FieldSpec {
	f.DefaultValue = &value
	return f
}

func (f FieldSpec) OnDelete(action OnDeleteAction) FieldSpec {
	f.OnDeleteAction = action
	return f
}

func (f FieldSpec) Min(value float64) FieldSpec {
	f.MinValue = &value
	return f
}

func (f FieldSpec) Max(value float64) FieldSpec {
	f.MaxValue = &value
	return f
}

func (f FieldSpec) MinLength(value int) FieldSpec {
	f.MinLen = &value
	return f
}

func (f FieldSpec) MaxLength(value int) FieldSpec {
	f.MaxLen = &value
	return f
}

func (f FieldSpec) AllowedValues(values ...string) FieldSpec {
	f.Allowed = schemaStrings(values)
	return f
}

func DefineCollection(name string, mode CollectionMode) CollectionDef {
	return CollectionDef{Name: name, Mode: mode}
}

func DefineRelation(field, targetCollection string) RelationSpec {
	return RelationSpec{
		TargetCollection: targetCollection,
		LocalField:       field,
		TargetField:      "id",
	}
}

func (d CollectionDef) WithDescription(desc string) CollectionDef {
	d.Description = desc
	return d
}

func (d CollectionDef) Field(name string, spec FieldSpec) CollectionDef {
	fields := make([]NamedField, len(d.Fields), len(d.Fields)+1)
	copy(fields, d.Fields)
	for i := range fields {
		if fields[i].Name == name {
			fields[i].Spec = spec
			d.Fields = fields
			return d
		}
	}
	d.Fields = append(fields, NamedField{Name: name, Spec: spec})
	return d
}

func (d CollectionDef) Relation(name string, spec RelationSpec) CollectionDef {
	relations := make([]NamedRelation, len(d.Relations), len(d.Relations)+1)
	copy(relations, d.Relations)
	for i := range relations {
		if relations[i].Name == name {
			relations[i].Spec = spec
			d.Relations = relations
			return d
		}
	}
	d.Relations = append(relations, NamedRelation{Name: name, Spec: spec})
	return d
}

func (d CollectionDef) Index(spec IndexSpec) CollectionDef {
	indexes := make([]IndexSpec, len(d.Indexes), len(d.Indexes)+1)
	copy(indexes, d.Indexes)
	d.Indexes = append(indexes, spec)
	return d
}

func (d CollectionDef) ToCreateRequest() CreateCollectionRequest {
	req := CreateCollectionRequest{
		Name:        d.Name,
		Mode:        collectionModeWire(d.Mode),
		Description: d.Description,
	}
	if len(d.Fields) > 0 {
		req.Fields = make([]FieldDefinition, len(d.Fields))
		for i := range d.Fields {
			req.Fields[i] = ToFieldDefinition(d.Fields[i].Name, d.Fields[i].Spec)
		}
	}
	if len(d.Indexes) > 0 {
		req.Indexes = make([]IndexDefinition, len(d.Indexes))
		for i := range d.Indexes {
			req.Indexes[i] = ToIndexDefinition(d.Indexes[i])
		}
	}
	if len(d.Relations) > 0 {
		req.Relations = make([]RelationDefinition, len(d.Relations))
		for i := range d.Relations {
			req.Relations[i] = ToRelationDefinition(d.Relations[i].Name, d.Relations[i].Spec)
		}
	}
	return req
}

func ToFieldDefinition(name string, spec FieldSpec) FieldDefinition {
	refCollection := spec.RefCollection
	if refCollection == "" {
		refCollection = spec.Ref
	}
	def := FieldDefinition{
		Name:          name,
		Type:          fieldTypeWire(spec.Type),
		Required:      schemaFlag(spec.IsRequired),
		Unique:        schemaFlag(spec.IsUnique),
		RefCollection: refCollection,
		OnDelete:      onDeleteWire(spec.OnDeleteAction),
		Searchable:    schemaFlag(spec.IsSearchable),
	}
	if spec.DefaultValue != nil {
		v := *spec.DefaultValue
		def.DefaultValue = &v
	}
	if spec.MinValue != nil {
		v := *spec.MinValue
		def.Min = &v
	}
	if spec.MaxValue != nil {
		v := *spec.MaxValue
		def.Max = &v
	}
	if spec.MinLen != nil {
		v := *spec.MinLen
		def.MinLength = &v
	}
	if spec.MaxLen != nil {
		v := *spec.MaxLen
		def.MaxLength = &v
	}
	if spec.Allowed != nil {
		def.AllowedValues = schemaStrings(spec.Allowed)
	}
	return def
}

func ToRelationDefinition(name string, spec RelationSpec) RelationDefinition {
	return RelationDefinition{
		Name:             name,
		TargetCollection: spec.TargetCollection,
		LocalField:       spec.LocalField,
		TargetField:      spec.TargetField,
		Many:             schemaFlag(spec.Many),
	}
}

func ToIndexDefinition(spec IndexSpec) IndexDefinition {
	fields := make([]string, len(spec.Fields))
	copy(fields, spec.Fields)
	return IndexDefinition{Name: spec.Name, Fields: fields, Unique: schemaFlag(spec.Unique)}
}

func schemaFlag(v *bool) bool {
	return v != nil && *v
}

func schemaStrings(values []string) []string {
	if values == nil {
		return nil
	}
	out := make([]string, len(values))
	copy(out, values)
	return out
}

func collectionModeWire(mode CollectionMode) CollectionMode {
	switch mode {
	case "schemaless":
		return ModeSchemaless
	case "schema":
		return ModeSchema
	case "hybrid":
		return ModeHybrid
	}
	return mode
}

func fieldTypeWire(t FieldType) FieldType {
	switch t {
	case "text":
		return FieldText
	case "whole":
		return FieldWhole
	case "real":
		return FieldReal
	case "bool":
		return FieldBool
	case "datetime":
		return FieldDateTime
	case "json":
		return FieldJSON
	case "ref":
		return FieldRef
	}
	return t
}

func onDeleteWire(action OnDeleteAction) OnDeleteAction {
	switch action {
	case "restrict":
		return OnDeleteRestrict
	case "cascade":
		return OnDeleteCascade
	case "setNull":
		return OnDeleteSetNull
	}
	return action
}
