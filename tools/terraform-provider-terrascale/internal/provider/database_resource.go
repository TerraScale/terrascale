package provider

import (
	"context"
	"fmt"
	"strings"

	terrascale "github.com/TerraScale/terrascale/sdk/go"
	"github.com/hashicorp/terraform-plugin-framework-validators/setvalidator"
	"github.com/hashicorp/terraform-plugin-framework/attr"
	"github.com/hashicorp/terraform-plugin-framework/diag"
	"github.com/hashicorp/terraform-plugin-framework/path"
	"github.com/hashicorp/terraform-plugin-framework/resource"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/booldefault"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/planmodifier"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/setplanmodifier"
	"github.com/hashicorp/terraform-plugin-framework/resource/schema/stringplanmodifier"
	"github.com/hashicorp/terraform-plugin-framework/schema/validator"
	"github.com/hashicorp/terraform-plugin-framework/types"
)

var (
	_ resource.Resource                = (*databaseResource)(nil)
	_ resource.ResourceWithConfigure   = (*databaseResource)(nil)
	_ resource.ResourceWithModifyPlan  = (*databaseResource)(nil)
	_ resource.ResourceWithImportState = (*databaseResource)(nil)
)

type databaseResource struct {
	data *providerData
}

type databaseResourceModel struct {
	ID                 types.String `tfsdk:"id"`
	DatabaseID         types.String `tfsdk:"database_id"`
	ProjectID          types.String `tfsdk:"project_id"`
	Name               types.String `tfsdk:"name"`
	Regions            types.Set    `tfsdk:"regions"`
	DeletionProtection types.Bool   `tfsdk:"deletion_protection"`
	CreatedAt          types.String `tfsdk:"created_at"`
	Tier               types.String `tfsdk:"tier"`
	Hot                types.Bool   `tfsdk:"hot"`
	CollectionCount    types.Int64  `tfsdk:"collection_count"`
}

func NewDatabaseResource() resource.Resource {
	return &databaseResource{}
}

func (r *databaseResource) Metadata(_ context.Context, req resource.MetadataRequest, resp *resource.MetadataResponse) {
	resp.TypeName = req.ProviderTypeName + "_database"
}

func (r *databaseResource) Schema(_ context.Context, _ resource.SchemaRequest, resp *resource.SchemaResponse) {
	resp.Schema = schema.Schema{
		Description: "Manages a TerraScale database within a project. Protected from accidental deletion and replacement by default via deletion_protection = true.",
		Attributes: map[string]schema.Attribute{
			"id": schema.StringAttribute{
				Computed:    true,
				Description: "Canonical resource identifier in '<project_id>/<name>' format.",
				PlanModifiers: []planmodifier.String{
					stringplanmodifier.UseStateForUnknown(),
				},
			},
			"database_id": schema.StringAttribute{
				Computed:    true,
				Description: "Server-assigned database identifier.",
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
			"name": schema.StringAttribute{
				Required:    true,
				Description: "Database name matching ^[a-z][a-z0-9_]{0,62}$. Immutable after creation.",
				Validators: []validator.String{
					identifierValidator(),
				},
			},
			"regions": schema.SetAttribute{
				Optional:    true,
				Computed:    true,
				ElementType: types.StringType,
				Description: "Set of lowercase region IDs where this database is placed. Defaults to the server's resolved regions when omitted. Immutable after creation.",
				PlanModifiers: []planmodifier.Set{
					setplanmodifier.UseStateForUnknown(),
				},
				Validators: []validator.Set{
					setvalidator.SizeAtLeast(1),
					setvalidator.ValueStringsAre(regionIDValidator()),
				},
			},
			"deletion_protection": schema.BoolAttribute{
				Optional:    true,
				Computed:    true,
				Default:     booldefault.StaticBool(true),
				Description: "Prevents accidental deletion or replacement of the database. Defaults to true. Set to false and apply before destroying or replacing.",
			},
			"created_at": schema.StringAttribute{
				Computed:    true,
				Description: "Timestamp when the database was created.",
				PlanModifiers: []planmodifier.String{
					stringplanmodifier.UseStateForUnknown(),
				},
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

func (r *databaseResource) Configure(_ context.Context, req resource.ConfigureRequest, resp *resource.ConfigureResponse) {
	if req.ProviderData == nil {
		return
	}
	data, ok := req.ProviderData.(*providerData)
	if !ok {
		resp.Diagnostics.AddError("Unexpected provider data type", fmt.Sprintf("Expected *providerData, got %T.", req.ProviderData))
		return
	}
	r.data = data
}

func (r *databaseResource) ModifyPlan(ctx context.Context, req resource.ModifyPlanRequest, resp *resource.ModifyPlanResponse) {
	if r.data == nil {
		return
	}

	if req.Plan.Raw.IsNull() {
		var state databaseResourceModel
		resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
		if resp.Diagnostics.HasError() {
			return
		}
		if state.DeletionProtection.IsNull() || state.DeletionProtection.ValueBool() {
			resp.Diagnostics.AddError(
				"Database deletion is protected",
				fmt.Sprintf(
					"Cannot destroy database %q in project %q while deletion_protection is true. Set deletion_protection = false and apply before destroying.",
					state.Name.ValueString(),
					state.ProjectID.ValueString(),
				),
			)
		}
		return
	}

	var config, plan databaseResourceModel
	resp.Diagnostics.Append(req.Config.Get(ctx, &config)...)
	resp.Diagnostics.Append(req.Plan.Get(ctx, &plan)...)
	if resp.Diagnostics.HasError() {
		return
	}

	if config.ProjectID.IsNull() {
		if r.data.defaultProjectID == "" {
			resp.Diagnostics.AddAttributeError(
				path.Root("project_id"),
				"Missing project_id",
				fmt.Sprintf("Set project_id on terrascale_database, in the provider block, or via %s.", envProjectID),
			)
			return
		}
		plan.ProjectID = types.StringValue(r.data.defaultProjectID)
	} else if !config.ProjectID.IsUnknown() && strings.TrimSpace(config.ProjectID.ValueString()) == "" {
		resp.Diagnostics.AddAttributeError(
			path.Root("project_id"),
			"Invalid project_id",
			"project_id must not be empty or whitespace when set. Omit project_id to inherit the provider default.",
		)
		return
	}

	if req.State.Raw.IsNull() {
		if !plan.ProjectID.IsUnknown() && !plan.ProjectID.IsNull() && !plan.Name.IsUnknown() && !plan.Name.IsNull() {
			plan.ID = types.StringValue(databaseResourceID(plan.ProjectID.ValueString(), plan.Name.ValueString()))
		}
		resp.Diagnostics.Append(resp.Plan.Set(ctx, &plan)...)
		return
	}

	var state databaseResourceModel
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	var changedNames []string
	var replacePaths []path.Path

	if plan.ProjectID.IsUnknown() || plan.ProjectID.ValueString() != state.ProjectID.ValueString() {
		changedNames = append(changedNames, "project_id")
		replacePaths = append(replacePaths, path.Root("project_id"))
	}
	if plan.Name.IsUnknown() || plan.Name.ValueString() != state.Name.ValueString() {
		changedNames = append(changedNames, "name")
		replacePaths = append(replacePaths, path.Root("name"))
	}
	if !config.Regions.IsNull() && (plan.Regions.IsUnknown() || !plan.Regions.Equal(state.Regions)) {
		changedNames = append(changedNames, "regions")
		replacePaths = append(replacePaths, path.Root("regions"))
	}

	if len(replacePaths) > 0 {
		if state.DeletionProtection.IsNull() || state.DeletionProtection.ValueBool() {
			resp.Diagnostics.AddError(
				"Database replacement is blocked by deletion_protection",
				fmt.Sprintf(
					"Changing immutable attribute(s) (%s) on database %q requires destroying and recreating the database, which permanently deletes all collections and documents. Set deletion_protection = false and apply first if you intend to replace this database.",
					strings.Join(changedNames, ", "),
					state.Name.ValueString(),
				),
			)
			return
		}

		for _, p := range replacePaths {
			resp.RequiresReplace.Append(p)
		}
		if !plan.ProjectID.IsUnknown() && !plan.Name.IsUnknown() {
			plan.ID = types.StringValue(databaseResourceID(plan.ProjectID.ValueString(), plan.Name.ValueString()))
		} else {
			plan.ID = types.StringUnknown()
		}
		plan.DatabaseID = types.StringUnknown()
		plan.CreatedAt = types.StringUnknown()
		plan.Tier = types.StringUnknown()
		plan.Hot = types.BoolUnknown()
		plan.CollectionCount = types.Int64Unknown()
		if config.Regions.IsNull() {
			plan.Regions = types.SetUnknown(types.StringType)
		}
		resp.Diagnostics.Append(resp.Plan.Set(ctx, &plan)...)
		return
	}

	plan.ID = state.ID
	plan.DatabaseID = state.DatabaseID
	plan.CreatedAt = state.CreatedAt
	if config.Regions.IsNull() {
		plan.Regions = state.Regions
	}
	resp.Diagnostics.Append(resp.Plan.Set(ctx, &plan)...)
}

func (r *databaseResource) Create(ctx context.Context, req resource.CreateRequest, resp *resource.CreateResponse) {
	var plan databaseResourceModel
	resp.Diagnostics.Append(req.Plan.Get(ctx, &plan)...)
	if resp.Diagnostics.HasError() {
		return
	}

	projectID := plan.ProjectID.ValueString()
	if projectID == "" {
		projectID = r.data.defaultProjectID
	}
	if projectID == "" {
		resp.Diagnostics.AddAttributeError(
			path.Root("project_id"),
			"Missing project_id",
			fmt.Sprintf("Set project_id on terrascale_database, in the provider block, or via %s.", envProjectID),
		)
		return
	}

	name := plan.Name.ValueString()
	var opts []terrascale.CreateDatabaseOptions
	if !plan.Regions.IsNull() && !plan.Regions.IsUnknown() {
		var regions []string
		resp.Diagnostics.Append(plan.Regions.ElementsAs(ctx, &regions, false)...)
		if resp.Diagnostics.HasError() {
			return
		}
		opts = append(opts, terrascale.CreateDatabaseOptions{Regions: sortedStrings(regions)})
	}

	created, err := r.data.client.Projects().CreateDatabase(ctx, projectID, name, opts...)
	if err != nil {
		detail := formatSDKError(err)
		if terrascale.IsConflict(err) {
			detail += fmt.Sprintf(". If this database already exists, import it with: terraform import terrascale_database.<label> %s", databaseResourceID(projectID, name))
		}
		resp.Diagnostics.AddError("Unable to create TerraScale database", detail)
		return
	}

	var state databaseResourceModel
	state.DeletionProtection = plan.DeletionProtection
	if state.DeletionProtection.IsNull() || state.DeletionProtection.IsUnknown() {
		state.DeletionProtection = types.BoolValue(true)
	}

	createdProjectID := created.ProjectID
	if createdProjectID == "" {
		createdProjectID = projectID
	}
	createdName := created.Name
	if createdName == "" {
		createdName = name
	}

	details, err := r.data.client.Projects().GetDatabase(ctx, createdProjectID, createdName)
	if err != nil {
		state.ID = types.StringValue(databaseResourceID(createdProjectID, createdName))
		state.DatabaseID = types.StringValue(created.ID)
		state.ProjectID = types.StringValue(createdProjectID)
		state.Name = types.StringValue(createdName)
		state.CreatedAt = types.StringValue(created.CreatedAt)
		state.Tier = types.StringNull()
		state.Hot = types.BoolNull()
		state.CollectionCount = types.Int64Null()
		if len(created.Regions) > 0 {
			regionsSet, regionDiags := regionsToSet(ctx, created.Regions)
			if !regionDiags.HasError() {
				state.Regions = regionsSet
			} else {
				state.Regions = types.SetNull(types.StringType)
			}
		} else if !plan.Regions.IsNull() && !plan.Regions.IsUnknown() {
			state.Regions = plan.Regions
		} else {
			state.Regions = types.SetNull(types.StringType)
		}
		resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
		resp.Diagnostics.AddError("Created database but failed to read details", formatSDKError(err))
		return
	}

	resp.Diagnostics.Append(populateDatabaseState(ctx, &state, details)...)
	if resp.Diagnostics.HasError() {
		return
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}

func (r *databaseResource) Read(ctx context.Context, req resource.ReadRequest, resp *resource.ReadResponse) {
	var state databaseResourceModel
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	projectID := state.ProjectID.ValueString()
	name := state.Name.ValueString()
	if (projectID == "" || name == "") && !state.ID.IsNull() && !state.ID.IsUnknown() {
		parsedProject, parsedName, err := parseDatabaseImportID(state.ID.ValueString(), r.data.defaultProjectID)
		if err != nil {
			resp.Diagnostics.AddError("Invalid database resource state ID", err.Error())
			return
		}
		projectID = parsedProject
		name = parsedName
	}

	details, err := r.data.client.Projects().GetDatabase(ctx, projectID, name)
	if err != nil {
		if terrascale.IsNotFound(err) {
			resp.State.RemoveResource(ctx)
			return
		}
		resp.Diagnostics.AddError("Unable to read TerraScale database", formatSDKError(err))
		return
	}

	if state.DeletionProtection.IsNull() || state.DeletionProtection.IsUnknown() {
		state.DeletionProtection = types.BoolValue(true)
	}
	resp.Diagnostics.Append(populateDatabaseState(ctx, &state, details)...)
	if resp.Diagnostics.HasError() {
		return
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}

func (r *databaseResource) Update(ctx context.Context, req resource.UpdateRequest, resp *resource.UpdateResponse) {
	var plan, state databaseResourceModel
	resp.Diagnostics.Append(req.Plan.Get(ctx, &plan)...)
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	if plan.ProjectID.ValueString() != state.ProjectID.ValueString() ||
		plan.Name.ValueString() != state.Name.ValueString() ||
		(!plan.Regions.IsUnknown() && !plan.Regions.Equal(state.Regions)) {
		resp.Diagnostics.AddError(
			"Immutable database attributes cannot be updated in place",
			"project_id, name, and regions are immutable; only deletion_protection can be updated in place.",
		)
		return
	}

	details, err := r.data.client.Projects().GetDatabase(ctx, state.ProjectID.ValueString(), state.Name.ValueString())
	if err != nil {
		resp.Diagnostics.AddError("Unable to refresh TerraScale database during update", formatSDKError(err))
		return
	}

	state.DeletionProtection = plan.DeletionProtection
	resp.Diagnostics.Append(populateDatabaseState(ctx, &state, details)...)
	if resp.Diagnostics.HasError() {
		return
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}

func (r *databaseResource) Delete(ctx context.Context, req resource.DeleteRequest, resp *resource.DeleteResponse) {
	var state databaseResourceModel
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	if state.DeletionProtection.IsNull() || state.DeletionProtection.ValueBool() {
		resp.Diagnostics.AddError(
			"Database deletion is protected",
			fmt.Sprintf(
				"Cannot destroy database %q in project %q while deletion_protection is true. Set deletion_protection = false and apply before destroying.",
				state.Name.ValueString(),
				state.ProjectID.ValueString(),
			),
		)
		return
	}

	_, err := r.data.client.Projects().DeleteDatabase(ctx, state.ProjectID.ValueString(), state.Name.ValueString())
	if err != nil {
		if terrascale.IsNotFound(err) {
			return
		}
		resp.Diagnostics.AddError("Unable to delete TerraScale database", formatSDKError(err))
		return
	}
}

func (r *databaseResource) ImportState(ctx context.Context, req resource.ImportStateRequest, resp *resource.ImportStateResponse) {
	projectID, name, err := parseDatabaseImportID(req.ID, r.data.defaultProjectID)
	if err != nil {
		resp.Diagnostics.AddError("Invalid database import ID", err.Error())
		return
	}

	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("id"), databaseResourceID(projectID, name))...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("project_id"), projectID)...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("name"), name)...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("deletion_protection"), true)...)
}

func populateDatabaseState(ctx context.Context, state *databaseResourceModel, details *terrascale.DatabaseDetails) diag.Diagnostics {
	var diags diag.Diagnostics
	state.ID = types.StringValue(databaseResourceID(details.ProjectID, details.Name))
	state.DatabaseID = types.StringValue(details.ID)
	state.ProjectID = types.StringValue(details.ProjectID)
	state.Name = types.StringValue(details.Name)
	state.CreatedAt = types.StringValue(details.CreatedAt)
	state.Tier = types.StringValue(details.Tier)
	state.Hot = types.BoolValue(details.Hot)
	state.CollectionCount = types.Int64Value(details.CollectionCount)

	regionsSet, regionDiags := regionsToSet(ctx, details.Regions)
	diags.Append(regionDiags...)
	state.Regions = regionsSet
	return diags
}

func regionsToSet(ctx context.Context, regions []string) (types.Set, diag.Diagnostics) {
	if len(regions) == 0 {
		return types.SetValue(types.StringType, []attr.Value{})
	}
	normalized := make([]string, len(regions))
	for i, region := range regions {
		normalized[i] = strings.ToLower(strings.TrimSpace(region))
	}
	return types.SetValueFrom(ctx, types.StringType, sortedStrings(normalized))
}
