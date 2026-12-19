package provider

import (
	"context"
	"fmt"

	"github.com/hashicorp/terraform-plugin-framework/datasource"
	"github.com/hashicorp/terraform-plugin-framework/datasource/schema"
	"github.com/hashicorp/terraform-plugin-framework/path"
	"github.com/hashicorp/terraform-plugin-framework/schema/validator"
	"github.com/hashicorp/terraform-plugin-framework/types"
)

var (
	_ datasource.DataSource              = (*collectionDataSource)(nil)
	_ datasource.DataSourceWithConfigure = (*collectionDataSource)(nil)
)

type collectionDataSource struct {
	data *providerData
}

type collectionDataSourceModel struct {
	ID        types.String `tfsdk:"id"`
	ProjectID types.String `tfsdk:"project_id"`
	Database  types.String `tfsdk:"database"`
	Name      types.String `tfsdk:"name"`
	Mode      types.String `tfsdk:"mode"`
	Fields    types.Map    `tfsdk:"fields"`
	Relations types.Map    `tfsdk:"relations"`
	Indexes   types.Map    `tfsdk:"indexes"`
}

func NewCollectionDataSource() datasource.DataSource {
	return &collectionDataSource{}
}

func (d *collectionDataSource) Metadata(_ context.Context, req datasource.MetadataRequest, resp *datasource.MetadataResponse) {
	resp.TypeName = req.ProviderTypeName + "_collection"
}

func (d *collectionDataSource) Schema(_ context.Context, _ datasource.SchemaRequest, resp *datasource.SchemaResponse) {
	resp.Schema = schema.Schema{
		Description: "Reads the schema definition of an existing TerraScale collection.",
		Attributes: map[string]schema.Attribute{
			"id": schema.StringAttribute{
				Computed:    true,
				Description: "Canonical identifier in '<project_id>/<database>/<name>' format.",
			},
			"project_id": schema.StringAttribute{
				Optional:    true,
				Computed:    true,
				Description: "Owning TerraScale project ID. Defaults to provider project_id or TERRASCALE_PROJECT_ID.",
				Validators: []validator.String{
					projectIDValidator(),
				},
			},
			"database": schema.StringAttribute{
				Required:    true,
				Description: "Database name matching ^[a-z][a-z0-9_]{0,62}$.",
				Validators: []validator.String{
					identifierValidator(),
				},
			},
			"name": schema.StringAttribute{
				Required:    true,
				Description: "Collection name matching ^[a-z][a-z0-9_]{0,62}$.",
				Validators: []validator.String{
					identifierValidator(),
				},
			},
			"mode": schema.StringAttribute{
				Computed:    true,
				Description: "Collection schema mode (Schemaless, Schema, or Hybrid).",
			},
			"fields": schema.MapNestedAttribute{
				Computed:    true,
				Description: "Typed fields defined on this collection.",
				NestedObject: schema.NestedAttributeObject{
					Attributes: map[string]schema.Attribute{
						"type":           schema.StringAttribute{Computed: true},
						"required":       schema.BoolAttribute{Computed: true},
						"unique":         schema.BoolAttribute{Computed: true},
						"ref_collection": schema.StringAttribute{Computed: true},
						"on_delete":      schema.StringAttribute{Computed: true},
						"default_value":  schema.StringAttribute{Computed: true},
						"searchable":     schema.BoolAttribute{Computed: true},
						"min":            schema.Float64Attribute{Computed: true},
						"max":            schema.Float64Attribute{Computed: true},
						"min_length":     schema.Int64Attribute{Computed: true},
						"max_length":     schema.Int64Attribute{Computed: true},
						"allowed_values": schema.ListAttribute{Computed: true, ElementType: types.StringType},
					},
				},
			},
			"relations": schema.MapNestedAttribute{
				Computed:    true,
				Description: "Named relations defined on this collection.",
				NestedObject: schema.NestedAttributeObject{
					Attributes: map[string]schema.Attribute{
						"target_collection": schema.StringAttribute{Computed: true},
						"local_field":       schema.StringAttribute{Computed: true},
						"target_field":      schema.StringAttribute{Computed: true},
						"many":              schema.BoolAttribute{Computed: true},
					},
				},
			},
			"indexes": schema.MapNestedAttribute{
				Computed:    true,
				Description: "Explicit secondary indexes defined on this collection.",
				NestedObject: schema.NestedAttributeObject{
					Attributes: map[string]schema.Attribute{
						"fields": schema.ListAttribute{Computed: true, ElementType: types.StringType},
						"unique": schema.BoolAttribute{Computed: true},
					},
				},
			},
		},
	}
}

func (d *collectionDataSource) Configure(_ context.Context, req datasource.ConfigureRequest, resp *datasource.ConfigureResponse) {
	if req.ProviderData == nil {
		return
	}
	data, ok := req.ProviderData.(*providerData)
	if !ok {
		resp.Diagnostics.AddError("Unexpected provider data type", fmt.Sprintf("Expected *providerData, got %T.", req.ProviderData))
		return
	}
	d.data = data
}

func (d *collectionDataSource) Read(ctx context.Context, req datasource.ReadRequest, resp *datasource.ReadResponse) {
	var config collectionDataSourceModel
	resp.Diagnostics.Append(req.Config.Get(ctx, &config)...)
	if resp.Diagnostics.HasError() {
		return
	}

	projectID := config.ProjectID.ValueString()
	if config.ProjectID.IsNull() || projectID == "" {
		projectID = d.data.defaultProjectID
	}
	if projectID == "" {
		resp.Diagnostics.AddAttributeError(
			path.Root("project_id"),
			"Missing project_id",
			fmt.Sprintf("Set project_id on data.terrascale_collection, in the provider block, or via %s.", envProjectID),
		)
		return
	}

	database := config.Database.ValueString()
	name := config.Name.ValueString()
	def, err := d.data.client.DBForProject(projectID, database).GetCollection(ctx, name)
	if err != nil {
		resp.Diagnostics.AddError("Unable to read TerraScale collection", formatSDKError(err))
		return
	}

	fieldsMap, diags := sdkFieldsToMap(ctx, def.Fields)
	resp.Diagnostics.Append(diags...)
	relationsMap, diags := sdkRelationsToMap(ctx, def.Relations)
	resp.Diagnostics.Append(diags...)
	indexesMap, diags := sdkIndexesToMap(ctx, def.Indexes)
	resp.Diagnostics.Append(diags...)
	if resp.Diagnostics.HasError() {
		return
	}

	state := collectionDataSourceModel{
		ID:        types.StringValue(collectionResourceID(projectID, database, def.Name)),
		ProjectID: types.StringValue(projectID),
		Database:  types.StringValue(database),
		Name:      types.StringValue(def.Name),
		Mode:      types.StringValue(string(def.Mode)),
		Fields:    fieldsMap,
		Relations: relationsMap,
		Indexes:   indexesMap,
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}
