package provider

import (
	"context"
	"fmt"
	"strings"

	terrascale "github.com/TerraScale/terrascale/sdk/go"
	"github.com/hashicorp/terraform-plugin-framework/diag"
	"github.com/hashicorp/terraform-plugin-framework/path"
	"github.com/hashicorp/terraform-plugin-framework/resource"
	"github.com/hashicorp/terraform-plugin-framework/types"
)

var (
	_ resource.Resource                   = (*collectionResource)(nil)
	_ resource.ResourceWithConfigure      = (*collectionResource)(nil)
	_ resource.ResourceWithValidateConfig = (*collectionResource)(nil)
	_ resource.ResourceWithModifyPlan     = (*collectionResource)(nil)
	_ resource.ResourceWithImportState    = (*collectionResource)(nil)
)

type collectionResource struct {
	data *providerData
}

func NewCollectionResource() resource.Resource {
	return &collectionResource{}
}

func (r *collectionResource) Metadata(_ context.Context, req resource.MetadataRequest, resp *resource.MetadataResponse) {
	resp.TypeName = req.ProviderTypeName + "_collection"
}

func (r *collectionResource) Configure(_ context.Context, req resource.ConfigureRequest, resp *resource.ConfigureResponse) {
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

func (r *collectionResource) ModifyPlan(ctx context.Context, req resource.ModifyPlanRequest, resp *resource.ModifyPlanResponse) {
	if r.data == nil {
		return
	}

	if req.Plan.Raw.IsNull() {
		var state collectionResourceModel
		resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
		if resp.Diagnostics.HasError() {
			return
		}
		if state.DeletionProtection.IsNull() || state.DeletionProtection.ValueBool() {
			resp.Diagnostics.AddError(
				"Collection deletion is protected",
				fmt.Sprintf(
					"Cannot destroy collection %q in database %q (project %q) while deletion_protection is true. Set deletion_protection = false and apply before destroying.",
					state.Name.ValueString(),
					state.Database.ValueString(),
					state.ProjectID.ValueString(),
				),
			)
		}
		return
	}

	var config, plan collectionResourceModel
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
				fmt.Sprintf("Set project_id on terrascale_collection, in the provider block, or via %s.", envProjectID),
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
		if !plan.ProjectID.IsUnknown() && !plan.Database.IsUnknown() && !plan.Name.IsUnknown() {
			plan.ID = types.StringValue(collectionResourceID(plan.ProjectID.ValueString(), plan.Database.ValueString(), plan.Name.ValueString()))
		}
		resp.Diagnostics.Append(resp.Plan.Set(ctx, &plan)...)
		return
	}

	var state collectionResourceModel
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
	if plan.Database.IsUnknown() || plan.Database.ValueString() != state.Database.ValueString() {
		changedNames = append(changedNames, "database")
		replacePaths = append(replacePaths, path.Root("database"))
	}
	if plan.Name.IsUnknown() || plan.Name.ValueString() != state.Name.ValueString() {
		changedNames = append(changedNames, "name")
		replacePaths = append(replacePaths, path.Root("name"))
	}
	if plan.Mode.IsUnknown() || plan.Mode.ValueString() != state.Mode.ValueString() {
		changedNames = append(changedNames, "mode")
		replacePaths = append(replacePaths, path.Root("mode"))
	}

	if len(replacePaths) > 0 {
		if state.DeletionProtection.IsNull() || state.DeletionProtection.ValueBool() {
			resp.Diagnostics.AddError(
				"Collection replacement is blocked by deletion_protection",
				fmt.Sprintf(
					"Changing immutable attribute(s) (%s) on collection %q requires dropping and recreating the collection, which permanently deletes all documents. Set deletion_protection = false and apply first if you intend to replace this collection.",
					strings.Join(changedNames, ", "),
					state.Name.ValueString(),
				),
			)
			return
		}

		for _, p := range replacePaths {
			resp.RequiresReplace.Append(p)
		}
		if !plan.ProjectID.IsUnknown() && !plan.Database.IsUnknown() && !plan.Name.IsUnknown() {
			plan.ID = types.StringValue(collectionResourceID(plan.ProjectID.ValueString(), plan.Database.ValueString(), plan.Name.ValueString()))
		} else {
			plan.ID = types.StringUnknown()
		}
		resp.Diagnostics.Append(resp.Plan.Set(ctx, &plan)...)
		return
	}

	if !plan.Fields.IsUnknown() && !state.Fields.IsUnknown() && !mapHasUnknownElement(plan.Fields) {
		stateFields, d := extractFieldsMap(ctx, state.Fields)
		resp.Diagnostics.Append(d...)
		planFields, d := extractFieldsMap(ctx, plan.Fields)
		resp.Diagnostics.Append(d...)
		if resp.Diagnostics.HasError() {
			return
		}

		var droppedFields []string
		for _, name := range sortedMapKeys(stateFields) {
			oldField := stateFields[name]
			newField, exists := planFields[name]
			if !exists {
				if oldField.Type.ValueString() == string(terrascale.FieldRef) {
					resp.Diagnostics.AddAttributeError(
						path.Root("fields"),
						"Cannot drop Ref field",
						fmt.Sprintf("Field %q on collection %q has type Ref (foreign key) and cannot be dropped in place by TerraScale.", name, state.Name.ValueString()),
					)
				} else {
					droppedFields = append(droppedFields, name)
				}
				continue
			}
			if !collectionFieldsCompatibleForPlan(oldField, newField) {
				resp.Diagnostics.AddAttributeError(
					path.Root("fields").AtMapKey(name),
					"Cannot modify existing field in place",
					fmt.Sprintf("Field %q on collection %q cannot be altered in place because TerraScale does not support modifying column definitions without dropping the column and deleting its values.", name, state.Name.ValueString()),
				)
			}
		}

		if len(droppedFields) > 0 && !plan.AllowFieldDrop.IsUnknown() && (plan.AllowFieldDrop.IsNull() || !plan.AllowFieldDrop.ValueBool()) {
			resp.Diagnostics.AddAttributeError(
				path.Root("fields"),
				"Field drop is blocked by allow_field_drop",
				fmt.Sprintf(
					"Removing field(s) [%s] from collection %q permanently deletes all stored values in those columns. Set allow_field_drop = true to confirm destructive field removal.",
					strings.Join(droppedFields, ", "),
					state.Name.ValueString(),
				),
			)
		}

		for _, name := range sortedMapKeys(planFields) {
			if _, existed := stateFields[name]; existed {
				continue
			}
			added := planFields[name]
			if !added.Required.IsUnknown() && added.Required.ValueBool() && added.DefaultValue.IsNull() {
				resp.Diagnostics.AddAttributeError(
					path.Root("fields").AtMapKey(name).AtName("default_value"),
					"New required field requires default_value",
					fmt.Sprintf("Adding required field %q to existing collection %q requires a non-null default_value.", name, state.Name.ValueString()),
				)
			}
			if !added.Type.IsUnknown() &&
				added.Type.ValueString() == string(terrascale.FieldRef) &&
				!added.DefaultValue.IsNull() &&
				!added.DefaultValue.IsUnknown() {
				resp.Diagnostics.AddAttributeError(
					path.Root("fields").AtMapKey(name).AtName("default_value"),
					"New Ref field cannot declare default_value",
					fmt.Sprintf("Adding Ref field %q to existing collection %q does not allow default_value.", name, state.Name.ValueString()),
				)
			}
		}
	}

	plan.ID = state.ID
	resp.Diagnostics.Append(resp.Plan.Set(ctx, &plan)...)
}

func (r *collectionResource) Create(ctx context.Context, req resource.CreateRequest, resp *resource.CreateResponse) {
	var plan collectionResourceModel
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
			fmt.Sprintf("Set project_id on terrascale_collection, in the provider block, or via %s.", envProjectID),
		)
		return
	}

	database := plan.Database.ValueString()
	createReq, d := buildCreateCollectionRequest(ctx, &plan)
	resp.Diagnostics.Append(d...)
	if resp.Diagnostics.HasError() {
		return
	}

	def, err := r.data.client.DBForProject(projectID, database).CreateCollection(ctx, createReq)
	if err != nil {
		detail := formatSDKError(err)
		if terrascale.IsConflict(err) || terrascale.ErrorCode(err) == terrascale.CodeCollectionExists {
			detail += fmt.Sprintf(". If this collection already exists, import it with: terraform import terrascale_collection.<label> %s", collectionResourceID(projectID, database, createReq.Name))
		}
		resp.Diagnostics.AddError("Unable to create TerraScale collection", detail)
		return
	}

	var state collectionResourceModel
	state.DeletionProtection = plan.DeletionProtection
	if state.DeletionProtection.IsNull() || state.DeletionProtection.IsUnknown() {
		state.DeletionProtection = types.BoolValue(true)
	}
	state.AllowFieldDrop = plan.AllowFieldDrop
	if state.AllowFieldDrop.IsNull() || state.AllowFieldDrop.IsUnknown() {
		state.AllowFieldDrop = types.BoolValue(false)
	}
	resp.Diagnostics.Append(populateCollectionState(ctx, &state, projectID, database, def)...)
	if resp.Diagnostics.HasError() {
		return
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}

func (r *collectionResource) Read(ctx context.Context, req resource.ReadRequest, resp *resource.ReadResponse) {
	var state collectionResourceModel
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	projectID := state.ProjectID.ValueString()
	database := state.Database.ValueString()
	name := state.Name.ValueString()
	if (projectID == "" || database == "" || name == "") && !state.ID.IsNull() && !state.ID.IsUnknown() {
		parsedProject, parsedDB, parsedName, err := parseCollectionImportID(state.ID.ValueString(), r.data.defaultProjectID)
		if err != nil {
			resp.Diagnostics.AddError("Invalid collection resource state ID", err.Error())
			return
		}
		projectID = parsedProject
		database = parsedDB
		name = parsedName
	}

	def, err := r.data.client.DBForProject(projectID, database).GetCollection(ctx, name)
	if err != nil {
		if terrascale.IsNotFound(err) {
			resp.State.RemoveResource(ctx)
			return
		}
		resp.Diagnostics.AddError("Unable to read TerraScale collection", formatSDKError(err))
		return
	}

	if state.DeletionProtection.IsNull() || state.DeletionProtection.IsUnknown() {
		state.DeletionProtection = types.BoolValue(true)
	}
	if state.AllowFieldDrop.IsNull() || state.AllowFieldDrop.IsUnknown() {
		state.AllowFieldDrop = types.BoolValue(false)
	}
	resp.Diagnostics.Append(populateCollectionState(ctx, &state, projectID, database, def)...)
	if resp.Diagnostics.HasError() {
		return
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &state)...)
}

func (r *collectionResource) Update(ctx context.Context, req resource.UpdateRequest, resp *resource.UpdateResponse) {
	var plan, state collectionResourceModel
	resp.Diagnostics.Append(req.Plan.Get(ctx, &plan)...)
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	projectID := state.ProjectID.ValueString()
	database := state.Database.ValueString()
	collName := state.Name.ValueString()

	if plan.ProjectID.ValueString() != projectID ||
		plan.Database.ValueString() != database ||
		plan.Name.ValueString() != collName ||
		plan.Mode.ValueString() != state.Mode.ValueString() {
		resp.Diagnostics.AddError(
			"Immutable collection attributes cannot be updated in place",
			"project_id, database, name, and mode are immutable.",
		)
		return
	}

	stateFields, d := extractFieldsMap(ctx, state.Fields)
	resp.Diagnostics.Append(d...)
	planFields, d := extractFieldsMap(ctx, plan.Fields)
	resp.Diagnostics.Append(d...)
	stateRelations, d := extractRelationsMap(ctx, state.Relations)
	resp.Diagnostics.Append(d...)
	planRelations, d := extractRelationsMap(ctx, plan.Relations)
	resp.Diagnostics.Append(d...)
	stateIndexes, d := extractIndexesMap(ctx, state.Indexes)
	resp.Diagnostics.Append(d...)
	planIndexes, d := extractIndexesMap(ctx, plan.Indexes)
	resp.Diagnostics.Append(d...)
	if resp.Diagnostics.HasError() {
		return
	}

	var fieldsToDrop []string
	var fieldsToAdd []string
	for _, name := range sortedMapKeys(stateFields) {
		oldField := stateFields[name]
		newField, exists := planFields[name]
		if !exists {
			if oldField.Type.ValueString() == string(terrascale.FieldRef) {
				resp.Diagnostics.AddError("Cannot drop Ref field", fmt.Sprintf("Field %q has type Ref and cannot be dropped in place.", name))
				return
			}
			fieldsToDrop = append(fieldsToDrop, name)
			continue
		}
		if !collectionFieldsEqual(oldField, newField) {
			resp.Diagnostics.AddError("Cannot modify existing field in place", fmt.Sprintf("Field %q cannot be altered in place.", name))
			return
		}
	}
	if len(fieldsToDrop) > 0 && !plan.AllowFieldDrop.ValueBool() {
		resp.Diagnostics.AddError("Field drop is blocked by allow_field_drop", "Set allow_field_drop = true to confirm destructive field removal.")
		return
	}
	for _, name := range sortedMapKeys(planFields) {
		if _, exists := stateFields[name]; !exists {
			fieldsToAdd = append(fieldsToAdd, name)
		}
	}

	var relationsToDrop []string
	var relationsToAdd []string
	for _, name := range sortedMapKeys(stateRelations) {
		newRel, exists := planRelations[name]
		if !exists || !collectionRelationsEqual(stateRelations[name], newRel) {
			relationsToDrop = append(relationsToDrop, name)
		}
	}
	for _, name := range sortedMapKeys(planRelations) {
		oldRel, exists := stateRelations[name]
		if !exists || !collectionRelationsEqual(oldRel, planRelations[name]) {
			relationsToAdd = append(relationsToAdd, name)
		}
	}

	var indexesToDrop []string
	var indexesToCreate []string
	for _, name := range sortedMapKeys(stateIndexes) {
		newIdx, exists := planIndexes[name]
		if !exists || !collectionIndexesEqual(stateIndexes[name], newIdx) {
			indexesToDrop = append(indexesToDrop, name)
		}
	}
	for _, name := range sortedMapKeys(planIndexes) {
		oldIdx, exists := stateIndexes[name]
		if !exists || !collectionIndexesEqual(oldIdx, planIndexes[name]) {
			indexesToCreate = append(indexesToCreate, name)
		}
	}

	db := r.data.client.DBForProject(projectID, database)
	persistPartial := func(summary string, err error) {
		resp.Diagnostics.AddError(summary, formatSDKError(err))
		if current, readErr := db.GetCollection(ctx, collName); readErr == nil {
			var refreshed collectionResourceModel
			refreshed.DeletionProtection = state.DeletionProtection
			refreshed.AllowFieldDrop = state.AllowFieldDrop
			var refreshDiags diag.Diagnostics
			refreshDiags.Append(populateCollectionState(ctx, &refreshed, projectID, database, current)...)
			if !refreshDiags.HasError() {
				resp.Diagnostics.Append(resp.State.Set(ctx, &refreshed)...)
			}
		}
	}

	for _, idxName := range indexesToDrop {
		if _, err := db.DropIndex(ctx, collName, idxName); err != nil && !terrascale.IsNotFound(err) {
			persistPartial(fmt.Sprintf("Unable to drop index %q", idxName), err)
			return
		}
	}

	for _, relName := range relationsToDrop {
		if _, err := db.DropRelation(ctx, collName, relName); err != nil {
			persistPartial(fmt.Sprintf("Unable to drop relation %q", relName), err)
			return
		}
	}

	for _, fieldName := range fieldsToDrop {
		if _, err := db.DropField(ctx, collName, fieldName); err != nil {
			persistPartial(fmt.Sprintf("Unable to drop field %q", fieldName), err)
			return
		}
	}

	for _, fieldName := range fieldsToAdd {
		spec, sd := toSDKFieldSpec(ctx, planFields[fieldName])
		resp.Diagnostics.Append(sd...)
		if resp.Diagnostics.HasError() {
			return
		}
		if _, err := db.AddField(ctx, collName, fieldName, spec); err != nil {
			persistPartial(fmt.Sprintf("Unable to add field %q", fieldName), err)
			return
		}
	}

	for _, relName := range relationsToAdd {
		if _, err := db.AddRelation(ctx, collName, relName, toSDKRelationSpec(planRelations[relName])); err != nil {
			persistPartial(fmt.Sprintf("Unable to add relation %q", relName), err)
			return
		}
	}

	for _, idxName := range indexesToCreate {
		idxDef, id := toSDKIndexDefinition(ctx, idxName, planIndexes[idxName])
		resp.Diagnostics.Append(id...)
		if resp.Diagnostics.HasError() {
			return
		}
		if _, err := db.CreateIndex(ctx, collName, idxDef.Name, idxDef.Fields, idxDef.Unique); err != nil {
			persistPartial(fmt.Sprintf("Unable to create index %q", idxName), err)
			return
		}
	}

	def, err := db.GetCollection(ctx, collName)
	if err != nil {
		resp.Diagnostics.AddError("Updated collection but failed to refresh state", formatSDKError(err))
		return
	}

	var updated collectionResourceModel
	updated.DeletionProtection = plan.DeletionProtection
	updated.AllowFieldDrop = plan.AllowFieldDrop
	resp.Diagnostics.Append(populateCollectionState(ctx, &updated, projectID, database, def)...)
	if resp.Diagnostics.HasError() {
		return
	}

	resp.Diagnostics.Append(resp.State.Set(ctx, &updated)...)
}

func (r *collectionResource) Delete(ctx context.Context, req resource.DeleteRequest, resp *resource.DeleteResponse) {
	var state collectionResourceModel
	resp.Diagnostics.Append(req.State.Get(ctx, &state)...)
	if resp.Diagnostics.HasError() {
		return
	}

	if state.DeletionProtection.IsNull() || state.DeletionProtection.ValueBool() {
		resp.Diagnostics.AddError(
			"Collection deletion is protected",
			fmt.Sprintf(
				"Cannot destroy collection %q in database %q (project %q) while deletion_protection is true. Set deletion_protection = false and apply before destroying.",
				state.Name.ValueString(),
				state.Database.ValueString(),
				state.ProjectID.ValueString(),
			),
		)
		return
	}

	_, err := r.data.client.DBForProject(state.ProjectID.ValueString(), state.Database.ValueString()).DropCollection(ctx, state.Name.ValueString())
	if err != nil {
		if terrascale.IsNotFound(err) {
			return
		}
		resp.Diagnostics.AddError("Unable to drop TerraScale collection", formatSDKError(err))
		return
	}
}

func (r *collectionResource) ImportState(ctx context.Context, req resource.ImportStateRequest, resp *resource.ImportStateResponse) {
	projectID, database, name, err := parseCollectionImportID(req.ID, r.data.defaultProjectID)
	if err != nil {
		resp.Diagnostics.AddError("Invalid collection import ID", err.Error())
		return
	}

	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("id"), collectionResourceID(projectID, database, name))...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("project_id"), projectID)...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("database"), database)...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("name"), name)...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("deletion_protection"), true)...)
	resp.Diagnostics.Append(resp.State.SetAttribute(ctx, path.Root("allow_field_drop"), false)...)
}

func mapHasUnknownElement(m types.Map) bool {
	for _, elem := range m.Elements() {
		if elem.IsUnknown() {
			return true
		}
	}
	return false
}

func listHasUnknownElement(l types.List) bool {
	if l.IsUnknown() {
		return true
	}
	for _, elem := range l.Elements() {
		if elem.IsUnknown() {
			return true
		}
	}
	return false
}

func collectionFieldsCompatibleForPlan(oldField, newField collectionFieldModel) bool {
	if !oldField.Type.IsUnknown() && !newField.Type.IsUnknown() && !oldField.Type.Equal(newField.Type) {
		return false
	}
	if !oldField.Required.IsUnknown() && !newField.Required.IsUnknown() && !oldField.Required.Equal(newField.Required) {
		return false
	}
	if !oldField.Unique.IsUnknown() && !newField.Unique.IsUnknown() && !oldField.Unique.Equal(newField.Unique) {
		return false
	}
	if !oldField.RefCollection.IsUnknown() && !newField.RefCollection.IsUnknown() && !oldField.RefCollection.Equal(newField.RefCollection) {
		return false
	}
	if !oldField.OnDelete.IsUnknown() && !newField.OnDelete.IsUnknown() && !oldField.OnDelete.Equal(newField.OnDelete) {
		return false
	}
	if !oldField.DefaultValue.IsUnknown() && !newField.DefaultValue.IsUnknown() && !oldField.DefaultValue.Equal(newField.DefaultValue) {
		return false
	}
	if !oldField.Searchable.IsUnknown() && !newField.Searchable.IsUnknown() && !oldField.Searchable.Equal(newField.Searchable) {
		return false
	}
	if !oldField.Min.IsUnknown() && !newField.Min.IsUnknown() && !oldField.Min.Equal(newField.Min) {
		return false
	}
	if !oldField.Max.IsUnknown() && !newField.Max.IsUnknown() && !oldField.Max.Equal(newField.Max) {
		return false
	}
	if !oldField.MinLength.IsUnknown() && !newField.MinLength.IsUnknown() && !oldField.MinLength.Equal(newField.MinLength) {
		return false
	}
	if !oldField.MaxLength.IsUnknown() && !newField.MaxLength.IsUnknown() && !oldField.MaxLength.Equal(newField.MaxLength) {
		return false
	}
	if !listHasUnknownElement(oldField.AllowedValues) && !listHasUnknownElement(newField.AllowedValues) && !oldField.AllowedValues.Equal(newField.AllowedValues) {
		return false
	}
	return true
}
