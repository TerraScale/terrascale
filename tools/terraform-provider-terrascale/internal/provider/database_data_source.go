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
	_ datasource.DataSource              = (*databaseDataSource)(nil)
	_ datasource.DataSourceWithConfigure = (*databaseDataSource)(nil)
)

type databaseDataSource struct {
	data *providerData
}

type databaseDataSourceModel struct {
	ID              types.String `tfsdk:"id"`
	DatabaseID      types.String `tfsdk:"database_id"`
	ProjectID       types.String `tfsdk:"project_id"`
	Name            types.String `tfsdk:"name"`
	Regions         types.Set    `tfsdk:"regions"`
	CreatedAt       types.String `tfsdk:"created_at"`
	Tier            types.String `tfsdk:"tier"`
	Hot             types.Bool   `tfsdk:"hot"`
	CollectionCount types.Int64  `tfsdk:"collection_count"`
}

func NewDatabaseDataSource() datasource.DataSource {
	return &databaseDataSource{}
}

func (d *databaseDataSource) Metadata(_ context.Context, req datasource.MetadataRequest, resp *datasource.MetadataResponse) {
	resp.TypeName = req.ProviderTypeName + "_database"
}

func (d *databaseDataSource) Schema(_ context.Context, _ datasource.SchemaRequest, resp *datasource.SchemaResponse) {
	resp.Schema = schema.Schema{
		Description: "Reads metadata for an existing TerraScale database.",
		Attributes: map[string]schema.Attribute{
			"id": schema.StringAttribute{
				Computed:    true,
				Description: "Canonical identifier in '<project_id>/<name>' format.",
			},
			"database_id": schema.StringAttribute{
				Computed:    true,
				Description: "Server-assigned database identifier.",
			},
			"project_id": schema.StringAttribute{
				Optional:    true,
				Computed:    true,
				Description: "Owning TerraScale project ID. Defaults to provider project_id or TERRASCALE_PROJECT_ID.",
				Validators: []validator.String{
					projectIDValidator(),
				},
			},
			"name": schema.StringAttribute{
				Required:    true,
				Description: "Database name matching ^[a-z][a-z0-9_]{0,62}$.",
				Validators: []validator.String{
					identifierValidator(),
				},
			},
			"regions": schema.SetAttribute{
				Computed:    true,
				ElementType: types.StringType,
				Description: "Set of region IDs where this database is placed.",
			},
			"created_at": schema.StringAttribute{
				Computed:    true,
				Description: "Timestamp when the database was created.",
			},
			"tier": schema.StringAttribute{
				Computed:    true,
				Description: "Current storage tier (hot or cold).",
			},
			"hot": schema.BoolAttribute{
				Computed:    true,
				Description: "Whether the database is currently hot in local storage.",
			},
			"collection_count": schema.Int64Attribute{
				Computed:    true,
				Description: "Number of collections currently in the database.",
			},
		},
	}
}

func (d *databaseDataSource) Configure(_ context.Context, req datasource.ConfigureRequest, resp *datasource.ConfigureResponse) {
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

func (d *databaseDataSource) Read(ctx context.Context, req datasource.ReadRequest, resp *datasource.ReadResponse) {
	var config databaseDataSourceModel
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
			fmt.Sprintf("Set project_id on data.terrascale_database, in the provider block, or via %s.", envProjectID),
		)
		return
	}

	details, err := d.data.client.Projects().GetDatabase(ctx, projectID, config.Name.ValueString())
	if err != nil {
		resp.Diagnostics.AddError("Unable to read TerraScale database", formatSDKError(err))
		return
	}

	regionsSet, diags := regionsToSet(ctx, details.Regions)
	resp.Diagnostics.Append(diags...)
	if resp.Diagnostics.HasError() {
		return
	}

	state := databaseDataSourceModel{
		ID:              types.StringValue(databaseResourceID(details.ProjectID, details.Name)),
		DatabaseID:      types.StringValue(details.ID),
		ProjectID:       types.StringValue(details.ProjectID),
		Name:            types.StringValue(details.Name),
		Regions:         regionsSet,
		CreatedAt:       types.StringValue(details.CreatedAt),
		Tier:            types.StringValue(details.Tier),
		Hot:             types.BoolValue(details.Hot),
		CollectionCount: types.Int64Value(details.CollectionCount),
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}
