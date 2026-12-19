package provider

import (
	"context"
	"fmt"
	"math"
	"sort"

	terrascale "github.com/TerraScale/terrascale/sdk/go"
	"github.com/hashicorp/terraform-plugin-framework-validators/int64validator"
	"github.com/hashicorp/terraform-plugin-framework-validators/listvalidator"
	"github.com/hashicorp/terraform-plugin-framework-validators/stringvalidator"
	"github.com/hashicorp/terraform-plugin-framework/attr"
	"github.com/hashicorp/terraform-plugin-framework/diag"
	"github.com/hashicorp/terraform-plugin-framework/path"
	"github.com/hashicorp/terraform-plugin-framework/resource"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/booldefault"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/mapdefault"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/planmodifier"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/stringdefault"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/stringplanmodifier"
	"github.com/hashicorp/terraform-plugin-framework/schema/validator"
	"github.com/hashicorp/terraform-plugin-framework/types"
)

type collectionResourceModel struct {
	ID                 types.String `tfsdk:"id"`
	ProjectID          types.String `tfsdk:"project_id"`
	Database           types.String `tfsdk:"database"`
	Name               types.String `tfsdk:"name"`
	Mode               types.String `tfsdk:"mode"`
	DeletionProtection types.Bool   `tfsdk:"deletion_protection"`
	AllowFieldDrop     types.Bool   `tfsdk:"allow_field_drop"`
	Fields             types.Map    `tfsdk:"fields"`
	Relations          types.Map    `tfsdk:"relations"`
	Indexes            types.Map    `tfsdk:"indexes"`
}

type collectionFieldModel struct {
	Type          types.String  `tfsdk:"type"`
	Required      types.Bool    `tfsdk:"required"`
	Unique        types.Bool    `tfsdk:"unique"`
	RefCollection types.String  `tfsdk:"ref_collection"`
	OnDelete      types.String  `tfsdk:"on_delete"`
	DefaultValue  types.String  `tfsdk:"default_value"`
	Searchable    types.Bool    `tfsdk:"searchable"`
	Min           types.Float64 `tfsdk:"min"`
	Max           types.Float64 `tfsdk:"max"`
	MinLength     types.Int64   `tfsdk:"min_length"`
	MaxLength     types.Int64   `tfsdk:"max_length"`
	AllowedValues types.List    `tfsdk:"allowed_values"`
}

type collectionRelationModel struct {
	TargetCollection types.String `tfsdk:"target_collection"`
	LocalField       types.String `tfsdk:"local_field"`
	TargetField      types.String `tfsdk:"target_field"`
	Many             types.Bool   `tfsdk:"many"`
}

type collectionIndexModel struct {
	Fields types.List `tfsdk:"fields"`
	Unique types.Bool `tfsdk:"unique"`
}

var (
	collectionFieldAttrTypes = map[string]attr.Type{
		"type":           types.StringType,
		"required":       types.BoolType,
		"unique":         types.BoolType,
		"ref_collection": types.StringType,
		"on_delete":      types.StringType,
		"default_value":  types.StringType,
		"searchable":     types.BoolType,
		"min":            types.Float64Type,
		"max":            types.Float64Type,
		"min_length":     types.Int64Type,
		"max_length":     types.Int64Type,
		"allowed_values": types.ListType{ElemType: types.StringType},
	}
	collectionFieldObjectType = types.ObjectType{AttrTypes: collectionFieldAttrTypes}

	collectionRelationAttrTypes = map[string]attr.Type{
		"target_collection": types.StringType,
		"local_field":       types.StringType,
		"target_field":      types.StringType,
		"many":              types.BoolType,
	}
	collectionRelationObjectType = types.ObjectType{AttrTypes: collectionRelationAttrTypes}

	collectionIndexAttrTypes = map[string]attr.Type{
		"fields": types.ListType{ElemType: types.StringType},
		"unique": types.BoolType,
	}
	collectionIndexObjectType = types.ObjectType{AttrTypes: collectionIndexAttrTypes}
)

func (r *collectionResource) Schema(_ context.Context, _ resource.SchemaRequest, resp *resource.SchemaResponse) {
	resp.Schema = schema.Schema{
		Description: "Manages a TerraScale collection schema (mode, fields, relations, and secondary indexes) within a database. Protected from accidental deletion and replacement by default.",
		Attributes: map[string]schema.Attribute{
			"id": schema.StringAttribute{
				Computed:    true,
				Description: "Canonical resource identifier in '<project_id>/<database>/<name>' format.",
				PlanModifiers: []planmodifier.String{
					stringplanmodifier.UseStateForUnknown(),
				},
			},
			"project_id": schema.StringAttribute{
				Optional:    true,
				Computed:    true,
				Description: "Owning TerraScale project ID. Defaults to provider project_id or TERRASCALE_PROJECT_ID. Immutable after creation.",
				Validators: []validator.String{
					projectIDValidator(),
				},
			},
			"database": schema.StringAttribute{
				Required:    true,
				Description: "Database name matching ^[a-z][a-z0-9_]{0,62}$. Immutable after creation.",
				Validators: []validator.String{
					identifierValidator(),
				},
			},
			"name": schema.StringAttribute{
				Required:    true,
				Description: "Collection name matching ^[a-z][a-z0-9_]{0,62}$. Immutable after creation.",
				Validators: []validator.String{
					identifierValidator(),
				},
			},
			"mode": schema.StringAttribute{
				Optional:    true,
				Computed:    true,
				Default:     stringdefault.StaticString(string(terrascale.ModeSchemaless)),
				Description: "Collection schema mode: Schemaless, Schema, or Hybrid. Defaults to Schemaless. Immutable after creation.",
				Validators: []validator.String{
					stringvalidator.OneOf(
						string(terrascale.ModeSchemaless),
						string(terrascale.ModeSchema),
						string(terrascale.ModeHybrid),
					),
				},
			},
			"deletion_protection": schema.BoolAttribute{
				Optional:    true,
				Computed:    true,
				Default:     booldefault.StaticBool(true),
				Description: "Prevents accidental deletion or replacement of the collection. Defaults to true. Set to false and apply before destroying or replacing.",
			},
			"allow_field_drop": schema.BoolAttribute{
				Optional:    true,
				Computed:    true,
				Default:     booldefault.StaticBool(false),
				Description: "Allows dropping typed fields during in-place updates (permanently deletes column values). Defaults to false.",
			},
			"fields": schema.MapNestedAttribute{
				Optional:    true,
				Computed:    true,
				Default:     mapdefault.StaticValue(types.MapValueMust(collectionFieldObjectType, map[string]attr.Value{})),
				Description: "Map of typed fields keyed by field name (Schema and Hybrid modes only). Existing fields cannot be altered in place.",
				NestedObject: schema.NestedAttributeObject{
					Attributes: map[string]schema.Attribute{
						"type": schema.StringAttribute{
							Required:    true,
							Description: "Field type: Text, Whole, Real, Bool, DateTime, Json, or Ref.",
							Validators: []validator.String{
								stringvalidator.OneOf(
									string(terrascale.FieldText),
									string(terrascale.FieldWhole),
									string(terrascale.FieldReal),
									string(terrascale.FieldBool),
									string(terrascale.FieldDateTime),
									string(terrascale.FieldJSON),
									string(terrascale.FieldRef),
								),
							},
						},
						"required": schema.BoolAttribute{
							Optional:    true,
							Computed:    true,
							Default:     booldefault.StaticBool(false),
							Description: "Whether the field is NOT NULL. Defaults to false.",
						},
						"unique": schema.BoolAttribute{
							Optional:    true,
							Computed:    true,
							Default:     booldefault.StaticBool(false),
							Description: "Whether the field enforces a unique constraint. Defaults to false.",
						},
						"ref_collection": schema.StringAttribute{
							Optional:    true,
							Description: "Target collection name for Ref fields.",
							Validators: []validator.String{
								identifierValidator(),
							},
						},
						"on_delete": schema.StringAttribute{
							Optional:    true,
							Computed:    true,
							Default:     stringdefault.StaticString(string(terrascale.OnDeleteRestrict)),
							Description: "Foreign key delete behavior for Ref fields: Restrict, Cascade, or SetNull. Defaults to Restrict.",
							Validators: []validator.String{
								stringvalidator.OneOf(
									string(terrascale.OnDeleteRestrict),
									string(terrascale.OnDeleteCascade),
									string(terrascale.OnDeleteSetNull),
								),
							},
						},
						"default_value": schema.StringAttribute{
							Optional:    true,
							Description: "Optional default value string for the field.",
						},
						"searchable": schema.BoolAttribute{
							Optional:    true,
							Computed:    true,
							Default:     booldefault.StaticBool(false),
							Description: "Whether the field is indexed for full-text search. Defaults to false.",
						},
						"min": schema.Float64Attribute{
							Optional:    true,
							Description: "Minimum numeric value (Whole or Real fields only).",
						},
						"max": schema.Float64Attribute{
							Optional:    true,
							Description: "Maximum numeric value (Whole or Real fields only).",
						},
						"min_length": schema.Int64Attribute{
							Optional:    true,
							Description: "Minimum character length (Text fields only).",
							Validators: []validator.Int64{
								int64validator.Between(0, math.MaxInt32),
							},
						},
						"max_length": schema.Int64Attribute{
							Optional:    true,
							Description: "Maximum character length (Text fields only).",
							Validators: []validator.Int64{
								int64validator.Between(0, math.MaxInt32),
							},
						},
						"allowed_values": schema.ListAttribute{
							Optional:    true,
							ElementType: types.StringType,
							Description: "Allowed literal values (Text fields only; non-empty when set).",
							Validators: []validator.List{
								listvalidator.SizeAtLeast(1),
							},
						},
					},
				},
			},
			"relations": schema.MapNestedAttribute{
				Optional:    true,
				Computed:    true,
				Default:     mapdefault.StaticValue(types.MapValueMust(collectionRelationObjectType, map[string]attr.Value{})),
				Description: "Map of named relations keyed by relation name.",
				NestedObject: schema.NestedAttributeObject{
					Attributes: map[string]schema.Attribute{
						"target_collection": schema.StringAttribute{
							Required:    true,
							Description: "Target collection name.",
							Validators: []validator.String{
								identifierValidator(),
							},
						},
						"local_field": schema.StringAttribute{
							Required:    true,
							Description: "Local field path on this collection.",
							Validators: []validator.String{
								stringvalidator.LengthAtLeast(1),
							},
						},
						"target_field": schema.StringAttribute{
							Optional:    true,
							Computed:    true,
							Default:     stringdefault.StaticString("id"),
							Description: "Target field path on target_collection. Defaults to id.",
							Validators: []validator.String{
								stringvalidator.LengthAtLeast(1),
							},
						},
						"many": schema.BoolAttribute{
							Optional:    true,
							Computed:    true,
							Default:     booldefault.StaticBool(false),
							Description: "Whether the relation resolves to multiple target documents. Defaults to false.",
						},
					},
				},
			},
			"indexes": schema.MapNestedAttribute{
				Optional:    true,
				Computed:    true,
				Default:     mapdefault.StaticValue(types.MapValueMust(collectionIndexObjectType, map[string]attr.Value{})),
				Description: "Map of explicit secondary indexes keyed by index name.",
				NestedObject: schema.NestedAttributeObject{
					Attributes: map[string]schema.Attribute{
						"fields": schema.ListAttribute{
							Required:    true,
							ElementType: types.StringType,
							Description: "Ordered list of field paths included in the index.",
							Validators: []validator.List{
								listvalidator.SizeAtLeast(1),
								listvalidator.ValueStringsAre(stringvalidator.LengthAtLeast(1)),
							},
						},
						"unique": schema.BoolAttribute{
							Optional:    true,
							Computed:    true,
							Default:     booldefault.StaticBool(false),
							Description: "Whether the index enforces uniqueness. Defaults to false.",
						},
					},
				},
			},
		},
	}
}

func (r *collectionResource) ValidateConfig(ctx context.Context, req resource.ValidateConfigRequest, resp *resource.ValidateConfigResponse) {
	var config collectionResourceModel
	resp.Diagnostics.Append(req.Config.Get(ctx, &config)...)
	if resp.Diagnostics.HasError() {
		return
	}

	effectiveMode := string(terrascale.ModeSchemaless)
	modeKnown := true
	if config.Mode.IsUnknown() {
		modeKnown = false
	} else if !config.Mode.IsNull() {
		effectiveMode = config.Mode.ValueString()
	}

	if !config.Fields.IsNull() && !config.Fields.IsUnknown() {
		var fields map[string]collectionFieldModel
		resp.Diagnostics.Append(config.Fields.ElementsAs(ctx, &fields, false)...)
		if resp.Diagnostics.HasError() {
			return
		}
		if modeKnown && effectiveMode == string(terrascale.ModeSchemaless) && len(fields) > 0 {
			resp.Diagnostics.AddAttributeError(
				path.Root("fields"),
				"Schemaless collections cannot declare fields",
				"Use mode = \"Schema\" or mode = \"Hybrid\" to declare typed fields.",
			)
		}
		for name, f := range fields {
			fieldPath := path.Root("fields").AtMapKey(name)
			if !isValidIdentifier(name) {
				resp.Diagnostics.AddAttributeError(fieldPath, "Invalid field name", fmt.Sprintf("Field name %q must match ^[a-z][a-z0-9_]{0,62}$.", name))
			}
			if isReservedFieldName(name) {
				resp.Diagnostics.AddAttributeError(fieldPath, "Reserved field name", fmt.Sprintf("Field name %q is reserved by TerraScale.", name))
			}
			validateFieldConfig(fieldPath, name, f, &resp.Diagnostics)
		}
	}

	if !config.Relations.IsNull() && !config.Relations.IsUnknown() {
		var relations map[string]collectionRelationModel
		resp.Diagnostics.Append(config.Relations.ElementsAs(ctx, &relations, false)...)
		if resp.Diagnostics.HasError() {
			return
		}
		for name := range relations {
			if !isValidIdentifier(name) {
				resp.Diagnostics.AddAttributeError(
					path.Root("relations").AtMapKey(name),
					"Invalid relation name",
					fmt.Sprintf("Relation name %q must match ^[a-z][a-z0-9_]{0,62}$.", name),
				)
			}
		}
	}

	if !config.Indexes.IsNull() && !config.Indexes.IsUnknown() {
		var indexes map[string]collectionIndexModel
		resp.Diagnostics.Append(config.Indexes.ElementsAs(ctx, &indexes, false)...)
		if resp.Diagnostics.HasError() {
			return
		}
		for name := range indexes {
			if !isValidIdentifier(name) {
				resp.Diagnostics.AddAttributeError(
					path.Root("indexes").AtMapKey(name),
					"Invalid index name",
					fmt.Sprintf("Index name %q must match ^[a-z][a-z0-9_]{0,62}$.", name),
				)
			}
		}
	}
}

func validateFieldConfig(fieldPath path.Path, name string, f collectionFieldModel, diags *diag.Diagnostics) {
	if f.Type.IsUnknown() || f.Type.IsNull() {
		return
	}
	fieldType := f.Type.ValueString()

	if fieldType == string(terrascale.FieldRef) {
		if f.RefCollection.IsNull() {
			diags.AddAttributeError(
				fieldPath.AtName("ref_collection"),
				"Missing ref_collection for Ref field",
				fmt.Sprintf("Field %q has type Ref and must set ref_collection.", name),
			)
		}
		if !f.OnDelete.IsNull() && !f.OnDelete.IsUnknown() && f.OnDelete.ValueString() == string(terrascale.OnDeleteSetNull) {
			if !f.Required.IsNull() && !f.Required.IsUnknown() && f.Required.ValueBool() {
				diags.AddAttributeError(
					fieldPath.AtName("on_delete"),
					"Incompatible Ref field options",
					fmt.Sprintf("Field %q cannot set both required = true and on_delete = \"SetNull\".", name),
				)
			}
		}
	} else {
		if !f.RefCollection.IsNull() && !f.RefCollection.IsUnknown() {
			diags.AddAttributeError(
				fieldPath.AtName("ref_collection"),
				"Unexpected ref_collection",
				fmt.Sprintf("Field %q specifies ref_collection, which is only valid when type is Ref.", name),
			)
		}
		if !f.OnDelete.IsNull() && !f.OnDelete.IsUnknown() && f.OnDelete.ValueString() != string(terrascale.OnDeleteRestrict) {
			diags.AddAttributeError(
				fieldPath.AtName("on_delete"),
				"Unexpected on_delete",
				fmt.Sprintf("Field %q specifies on_delete = %q, which is only valid when type is Ref.", name, f.OnDelete.ValueString()),
			)
		}
	}

	isNumeric := fieldType == string(terrascale.FieldWhole) || fieldType == string(terrascale.FieldReal)
	if !isNumeric {
		if !f.Min.IsNull() && !f.Min.IsUnknown() {
			diags.AddAttributeError(fieldPath.AtName("min"), "Invalid min constraint", fmt.Sprintf("Field %q may only set min when type is Whole or Real.", name))
		}
		if !f.Max.IsNull() && !f.Max.IsUnknown() {
			diags.AddAttributeError(fieldPath.AtName("max"), "Invalid max constraint", fmt.Sprintf("Field %q may only set max when type is Whole or Real.", name))
		}
	} else {
		if !f.Min.IsNull() && !f.Min.IsUnknown() {
			v := f.Min.ValueFloat64()
			if math.IsNaN(v) || math.IsInf(v, 0) {
				diags.AddAttributeError(fieldPath.AtName("min"), "Non-finite min value", fmt.Sprintf("Field %q min must be finite.", name))
			}
		}
		if !f.Max.IsNull() && !f.Max.IsUnknown() {
			v := f.Max.ValueFloat64()
			if math.IsNaN(v) || math.IsInf(v, 0) {
				diags.AddAttributeError(fieldPath.AtName("max"), "Non-finite max value", fmt.Sprintf("Field %q max must be finite.", name))
			}
		}
		if !f.Min.IsNull() && !f.Min.IsUnknown() && !f.Max.IsNull() && !f.Max.IsUnknown() && f.Min.ValueFloat64() > f.Max.ValueFloat64() {
			diags.AddAttributeError(fieldPath.AtName("min"), "Invalid numeric range", fmt.Sprintf("Field %q min must be less than or equal to max.", name))
		}
	}

	isText := fieldType == string(terrascale.FieldText)
	if !isText {
		if !f.MinLength.IsNull() && !f.MinLength.IsUnknown() {
			diags.AddAttributeError(fieldPath.AtName("min_length"), "Invalid min_length constraint", fmt.Sprintf("Field %q may only set min_length when type is Text.", name))
		}
		if !f.MaxLength.IsNull() && !f.MaxLength.IsUnknown() {
			diags.AddAttributeError(fieldPath.AtName("max_length"), "Invalid max_length constraint", fmt.Sprintf("Field %q may only set max_length when type is Text.", name))
		}
		if !f.AllowedValues.IsNull() && !f.AllowedValues.IsUnknown() {
			diags.AddAttributeError(fieldPath.AtName("allowed_values"), "Invalid allowed_values constraint", fmt.Sprintf("Field %q may only set allowed_values when type is Text.", name))
		}
	} else if !f.MinLength.IsNull() && !f.MinLength.IsUnknown() && !f.MaxLength.IsNull() && !f.MaxLength.IsUnknown() {
		if f.MinLength.ValueInt64() > f.MaxLength.ValueInt64() {
			diags.AddAttributeError(fieldPath.AtName("min_length"), "Invalid length range", fmt.Sprintf("Field %q min_length must be less than or equal to max_length.", name))
		}
	}
}

func buildCreateCollectionRequest(ctx context.Context, model *collectionResourceModel) (terrascale.CreateCollectionRequest, diag.Diagnostics) {
	var diags diag.Diagnostics
	req := terrascale.CreateCollectionRequest{
		Name: model.Name.ValueString(),
		Mode: terrascale.CollectionMode(model.Mode.ValueString()),
	}

	fieldsMap, d := extractFieldsMap(ctx, model.Fields)
	diags.Append(d...)
	relationsMap, d := extractRelationsMap(ctx, model.Relations)
	diags.Append(d...)
	indexesMap, d := extractIndexesMap(ctx, model.Indexes)
	diags.Append(d...)
	if diags.HasError() {
		return req, diags
	}

	if len(fieldsMap) > 0 {
		names := sortedMapKeys(fieldsMap)
		req.Fields = make([]terrascale.FieldDefinition, 0, len(names))
		for _, name := range names {
			def, fd := toSDKFieldDefinition(ctx, name, fieldsMap[name])
			diags.Append(fd...)
			req.Fields = append(req.Fields, def)
		}
	}

	if len(relationsMap) > 0 {
		names := sortedMapKeys(relationsMap)
		req.Relations = make([]terrascale.RelationDefinition, 0, len(names))
		for _, name := range names {
			req.Relations = append(req.Relations, toSDKRelationDefinition(name, relationsMap[name]))
		}
	}

	if len(indexesMap) > 0 {
		names := sortedMapKeys(indexesMap)
		req.Indexes = make([]terrascale.IndexDefinition, 0, len(names))
		for _, name := range names {
			idx, id := toSDKIndexDefinition(ctx, name, indexesMap[name])
			diags.Append(id...)
			req.Indexes = append(req.Indexes, idx)
		}
	}

	return req, diags
}

func extractFieldsMap(ctx context.Context, m types.Map) (map[string]collectionFieldModel, diag.Diagnostics) {
	out := make(map[string]collectionFieldModel)
	if m.IsNull() || m.IsUnknown() {
		return out, nil
	}
	diags := m.ElementsAs(ctx, &out, false)
	return out, diags
}

func extractRelationsMap(ctx context.Context, m types.Map) (map[string]collectionRelationModel, diag.Diagnostics) {
	out := make(map[string]collectionRelationModel)
	if m.IsNull() || m.IsUnknown() {
		return out, nil
	}
	diags := m.ElementsAs(ctx, &out, false)
	return out, diags
}

func extractIndexesMap(ctx context.Context, m types.Map) (map[string]collectionIndexModel, diag.Diagnostics) {
	out := make(map[string]collectionIndexModel)
	if m.IsNull() || m.IsUnknown() {
		return out, nil
	}
	diags := m.ElementsAs(ctx, &out, false)
	return out, diags
}

func toSDKFieldDefinition(ctx context.Context, name string, f collectionFieldModel) (terrascale.FieldDefinition, diag.Diagnostics) {
	spec, diags := toSDKFieldSpec(ctx, f)
	return terrascale.ToFieldDefinition(name, spec), diags
}

func toSDKFieldSpec(ctx context.Context, f collectionFieldModel) (terrascale.FieldSpec, diag.Diagnostics) {
	var diags diag.Diagnostics
	onDelete := terrascale.OnDeleteRestrict
	if !f.OnDelete.IsNull() && !f.OnDelete.IsUnknown() && f.OnDelete.ValueString() != "" {
		onDelete = terrascale.OnDeleteAction(f.OnDelete.ValueString())
	}

	spec := terrascale.FieldSpec{
		Type:           terrascale.FieldType(f.Type.ValueString()),
		IsRequired:     terrascale.Bool(f.Required.ValueBool()),
		IsUnique:       terrascale.Bool(f.Unique.ValueBool()),
		OnDeleteAction: onDelete,
		IsSearchable:   terrascale.Bool(f.Searchable.ValueBool()),
	}
	if !f.RefCollection.IsNull() && !f.RefCollection.IsUnknown() {
		spec.RefCollection = f.RefCollection.ValueString()
	}
	if !f.DefaultValue.IsNull() && !f.DefaultValue.IsUnknown() {
		v := f.DefaultValue.ValueString()
		spec.DefaultValue = &v
	}
	if !f.Min.IsNull() && !f.Min.IsUnknown() {
		v := f.Min.ValueFloat64()
		spec.MinValue = &v
	}
	if !f.Max.IsNull() && !f.Max.IsUnknown() {
		v := f.Max.ValueFloat64()
		spec.MaxValue = &v
	}
	if !f.MinLength.IsNull() && !f.MinLength.IsUnknown() {
		v := int(f.MinLength.ValueInt64())
		spec.MinLen = &v
	}
	if !f.MaxLength.IsNull() && !f.MaxLength.IsUnknown() {
		v := int(f.MaxLength.ValueInt64())
		spec.MaxLen = &v
	}
	if !f.AllowedValues.IsNull() && !f.AllowedValues.IsUnknown() {
		var allowed []string
		diags.Append(f.AllowedValues.ElementsAs(ctx, &allowed, false)...)
		spec.Allowed = allowed
	}
	return spec, diags
}

func toSDKRelationDefinition(name string, r collectionRelationModel) terrascale.RelationDefinition {
	return terrascale.ToRelationDefinition(name, toSDKRelationSpec(r))
}

func toSDKRelationSpec(r collectionRelationModel) terrascale.RelationSpec {
	targetField := "id"
	if !r.TargetField.IsNull() && !r.TargetField.IsUnknown() && r.TargetField.ValueString() != "" {
		targetField = r.TargetField.ValueString()
	}
	return terrascale.RelationSpec{
		TargetCollection: r.TargetCollection.ValueString(),
		LocalField:       r.LocalField.ValueString(),
		TargetField:      targetField,
		Many:             terrascale.Bool(r.Many.ValueBool()),
	}
}

func toSDKIndexDefinition(ctx context.Context, name string, idx collectionIndexModel) (terrascale.IndexDefinition, diag.Diagnostics) {
	var fields []string
	diags := idx.Fields.ElementsAs(ctx, &fields, false)
	return terrascale.IndexDefinition{
		Name:   name,
		Fields: fields,
		Unique: idx.Unique.ValueBool(),
	}, diags
}

func populateCollectionState(ctx context.Context, state *collectionResourceModel, projectID, database string, def *terrascale.CollectionDefinition) diag.Diagnostics {
	var diags diag.Diagnostics
	state.ID = types.StringValue(collectionResourceID(projectID, database, def.Name))
	state.ProjectID = types.StringValue(projectID)
	state.Database = types.StringValue(database)
	state.Name = types.StringValue(def.Name)
	state.Mode = types.StringValue(string(def.Mode))

	fieldsMap, d := sdkFieldsToMap(ctx, def.Fields)
	diags.Append(d...)
	state.Fields = fieldsMap

	relationsMap, d := sdkRelationsToMap(ctx, def.Relations)
	diags.Append(d...)
	state.Relations = relationsMap

	indexesMap, d := sdkIndexesToMap(ctx, def.Indexes)
	diags.Append(d...)
	state.Indexes = indexesMap

	return diags
}

func sdkFieldsToMap(ctx context.Context, fields []terrascale.FieldDefinition) (types.Map, diag.Diagnostics) {
	var diags diag.Diagnostics
	entries := make(map[string]attr.Value, len(fields))
	for _, f := range fields {
		onDelete := string(f.OnDelete)
		if onDelete == "" {
			onDelete = string(terrascale.OnDeleteRestrict)
		}
		refColl := types.StringNull()
		if f.RefCollection != "" {
			refColl = types.StringValue(f.RefCollection)
		}
		defaultVal := types.StringNull()
		if f.DefaultValue != nil {
			defaultVal = types.StringValue(*f.DefaultValue)
		}
		minVal := types.Float64Null()
		if f.Min != nil {
			minVal = types.Float64Value(*f.Min)
		}
		maxVal := types.Float64Null()
		if f.Max != nil {
			maxVal = types.Float64Value(*f.Max)
		}
		minLen := types.Int64Null()
		if f.MinLength != nil {
			minLen = types.Int64Value(int64(*f.MinLength))
		}
		maxLen := types.Int64Null()
		if f.MaxLength != nil {
			maxLen = types.Int64Value(int64(*f.MaxLength))
		}
		allowed := types.ListNull(types.StringType)
		if len(f.AllowedValues) > 0 {
			listVal, d := types.ListValueFrom(ctx, types.StringType, f.AllowedValues)
			diags.Append(d...)
			allowed = listVal
		}
		obj, d := types.ObjectValue(collectionFieldAttrTypes, map[string]attr.Value{
			"type":           types.StringValue(string(f.Type)),
			"required":       types.BoolValue(f.Required),
			"unique":         types.BoolValue(f.Unique),
			"ref_collection": refColl,
			"on_delete":      types.StringValue(onDelete),
			"default_value":  defaultVal,
			"searchable":     types.BoolValue(f.Searchable),
			"min":            minVal,
			"max":            maxVal,
			"min_length":     minLen,
			"max_length":     maxLen,
			"allowed_values": allowed,
		})
		diags.Append(d...)
		entries[f.Name] = obj
	}
	result, d := types.MapValue(collectionFieldObjectType, entries)
	diags.Append(d...)
	return result, diags
}

func sdkRelationsToMap(_ context.Context, relations []terrascale.RelationDefinition) (types.Map, diag.Diagnostics) {
	var diags diag.Diagnostics
	entries := make(map[string]attr.Value, len(relations))
	for _, r := range relations {
		targetField := r.TargetField
		if targetField == "" {
			targetField = "id"
		}
		obj, d := types.ObjectValue(collectionRelationAttrTypes, map[string]attr.Value{
			"target_collection": types.StringValue(r.TargetCollection),
			"local_field":       types.StringValue(r.LocalField),
			"target_field":      types.StringValue(targetField),
			"many":              types.BoolValue(r.Many),
		})
		diags.Append(d...)
		entries[r.Name] = obj
	}
	result, d := types.MapValue(collectionRelationObjectType, entries)
	diags.Append(d...)
	return result, diags
}

func sdkIndexesToMap(ctx context.Context, indexes []terrascale.IndexDefinition) (types.Map, diag.Diagnostics) {
	var diags diag.Diagnostics
	entries := make(map[string]attr.Value, len(indexes))
	for _, idx := range indexes {
		fieldsList, d := types.ListValueFrom(ctx, types.StringType, idx.Fields)
		diags.Append(d...)
		obj, d := types.ObjectValue(collectionIndexAttrTypes, map[string]attr.Value{
			"fields": fieldsList,
			"unique": types.BoolValue(idx.Unique),
		})
		diags.Append(d...)
		entries[idx.Name] = obj
	}
	result, d := types.MapValue(collectionIndexObjectType, entries)
	diags.Append(d...)
	return result, diags
}

func collectionFieldsEqual(a, b collectionFieldModel) bool {
	return a.Type.Equal(b.Type) &&
		a.Required.Equal(b.Required) &&
		a.Unique.Equal(b.Unique) &&
		a.RefCollection.Equal(b.RefCollection) &&
		a.OnDelete.Equal(b.OnDelete) &&
		a.DefaultValue.Equal(b.DefaultValue) &&
		a.Searchable.Equal(b.Searchable) &&
		a.Min.Equal(b.Min) &&
		a.Max.Equal(b.Max) &&
		a.MinLength.Equal(b.MinLength) &&
		a.MaxLength.Equal(b.MaxLength) &&
		a.AllowedValues.Equal(b.AllowedValues)
}

func collectionRelationsEqual(a, b collectionRelationModel) bool {
	return a.TargetCollection.Equal(b.TargetCollection) &&
		a.LocalField.Equal(b.LocalField) &&
		a.TargetField.Equal(b.TargetField) &&
		a.Many.Equal(b.Many)
}

func collectionIndexesEqual(a, b collectionIndexModel) bool {
	return a.Fields.Equal(b.Fields) && a.Unique.Equal(b.Unique)
}

func sortedMapKeys[V any](m map[string]V) []string {
	keys := make([]string, 0, len(m))
	for k := range m {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	return keys
}
