package provider

import (
	"context"
	"fmt"
	"os"
	"strconv"
	"strings"
	"time"

	terrascale "github.com/TerraScale/terrascale/sdk/go"
	"github.com/hashicorp/terraform-plugin-framework-validators/int64validator"
	"github.com/hashicorp/terraform-plugin-framework/datasource"
	"github.com/hashicorp/terraform-plugin-framework/path"
	"github.com/hashicorp/terraform-plugin-framework/provider"
	"github.com/hashicorp/terraform-plugin-framework/provider/schema"
	"github.com/hashicorp/terraform-plugin-framework/resource"
	"github.com/hashicorp/terraform-plugin-framework/schema/validator"
	"github.com/hashicorp/terraform-plugin-framework/types"
)

const (
	envURL            = "TERRASCALE_URL"
	envAPIKey         = "TERRASCALE_API_KEY"
	envToken          = "TERRASCALE_TOKEN"
	envProjectID      = "TERRASCALE_PROJECT_ID"
	envTimeoutSeconds = "TERRASCALE_TIMEOUT_SECONDS"
	envMaxAttempts    = "TERRASCALE_MAX_ATTEMPTS"
)

var _ provider.Provider = (*TerraScaleProvider)(nil)

type TerraScaleProvider struct {
	version string
}

type providerModel struct {
	URL            types.String `tfsdk:"url"`
	APIKey         types.String `tfsdk:"api_key"`
	Token          types.String `tfsdk:"token"`
	ProjectID      types.String `tfsdk:"project_id"`
	TimeoutSeconds types.Int64  `tfsdk:"timeout_seconds"`
	MaxAttempts    types.Int64  `tfsdk:"max_attempts"`
	RegionURLs     types.Map    `tfsdk:"region_urls"`
}

type providerData struct {
	client           *terrascale.Client
	defaultProjectID string
}

func New(version string) func() provider.Provider {
	return func() provider.Provider {
		return &TerraScaleProvider{version: version}
	}
}

func (p *TerraScaleProvider) Metadata(_ context.Context, _ provider.MetadataRequest, resp *provider.MetadataResponse) {
	resp.TypeName = "terrascale"
	resp.Version = p.version
}

func (p *TerraScaleProvider) Schema(_ context.Context, _ provider.SchemaRequest, resp *provider.SchemaResponse) {
	resp.Schema = schema.Schema{
		Description: "Manage TerraScale databases and collections.",
		Attributes: map[string]schema.Attribute{
			"url": schema.StringAttribute{
				Optional:    true,
				Description: "TerraScale server base URL. Falls back to TERRASCALE_URL.",
			},
			"api_key": schema.StringAttribute{
				Optional:    true,
				Sensitive:   true,
				Description: "TerraScale API key with admin scope for DDL and database operations. Falls back to TERRASCALE_API_KEY when token is unset.",
			},
			"token": schema.StringAttribute{
				Optional:    true,
				Sensitive:   true,
				Description: "TerraScale Bearer access token. Mutually exclusive with api_key. Falls back to TERRASCALE_TOKEN when api_key is unset.",
			},
			"project_id": schema.StringAttribute{
				Optional:    true,
				Description: "Default TerraScale project ID for resources and data sources that omit project_id. Falls back to TERRASCALE_PROJECT_ID.",
			},
			"timeout_seconds": schema.Int64Attribute{
				Optional:    true,
				Description: "Per-request HTTP timeout in seconds. Falls back to TERRASCALE_TIMEOUT_SECONDS (defaults to 30).",
				Validators: []validator.Int64{
					int64validator.AtLeast(1),
				},
			},
			"max_attempts": schema.Int64Attribute{
				Optional:    true,
				Description: "Maximum HTTP attempts for retryable requests. Falls back to TERRASCALE_MAX_ATTEMPTS.",
				Validators: []validator.Int64{
					int64validator.AtLeast(1),
				},
			},
			"region_urls": schema.MapAttribute{
				Optional:    true,
				ElementType: types.StringType,
				Description: "Optional map of region ID to TerraScale regional endpoint URL.",
			},
		},
	}
}

func (p *TerraScaleProvider) Configure(ctx context.Context, req provider.ConfigureRequest, resp *provider.ConfigureResponse) {
	var config providerModel
	resp.Diagnostics.Append(req.Config.Get(ctx, &config)...)
	if resp.Diagnostics.HasError() {
		return
	}

	if config.URL.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("url"), "Unknown TerraScale URL", "Set url to a known value or configure TERRASCALE_URL.")
	}
	if config.APIKey.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("api_key"), "Unknown TerraScale API key", "Set api_key to a known value or configure TERRASCALE_API_KEY.")
	}
	if config.Token.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("token"), "Unknown TerraScale token", "Set token to a known value or configure TERRASCALE_TOKEN.")
	}
	if config.ProjectID.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("project_id"), "Unknown TerraScale project_id", "Set project_id to a known value or configure TERRASCALE_PROJECT_ID.")
	}
	if config.TimeoutSeconds.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("timeout_seconds"), "Unknown TerraScale timeout_seconds", "Set timeout_seconds to a known integer or configure TERRASCALE_TIMEOUT_SECONDS.")
	}
	if config.MaxAttempts.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("max_attempts"), "Unknown TerraScale max_attempts", "Set max_attempts to a known integer or configure TERRASCALE_MAX_ATTEMPTS.")
	}
	if config.RegionURLs.IsUnknown() {
		resp.Diagnostics.AddAttributeError(path.Root("region_urls"), "Unknown TerraScale region_urls", "Set region_urls to a known map value.")
	}
	if resp.Diagnostics.HasError() {
		return
	}

	serverURL := resolveStringConfig(config.URL, envURL)
	if serverURL == "" {
		resp.Diagnostics.AddAttributeError(
			path.Root("url"),
			"Missing TerraScale URL",
			fmt.Sprintf("Set url in the provider block or set the %s environment variable.", envURL),
		)
	}

	apiKey, token, authErr := resolveAuthCredentials(config.APIKey, config.Token)
	if authErr != "" {
		resp.Diagnostics.AddError("Invalid TerraScale authentication configuration", authErr)
	}

	timeoutSeconds, err := resolvePositiveInt64(config.TimeoutSeconds, envTimeoutSeconds)
	if err != nil {
		resp.Diagnostics.AddAttributeError(path.Root("timeout_seconds"), "Invalid TerraScale timeout_seconds", err.Error())
	}

	maxAttempts, err := resolvePositiveInt64(config.MaxAttempts, envMaxAttempts)
	if err != nil {
		resp.Diagnostics.AddAttributeError(path.Root("max_attempts"), "Invalid TerraScale max_attempts", err.Error())
	}

	var regionURLs map[string]string
	if !config.RegionURLs.IsNull() {
		regionURLs = make(map[string]string)
		resp.Diagnostics.Append(config.RegionURLs.ElementsAs(ctx, &regionURLs, false)...)
	}

	if resp.Diagnostics.HasError() {
		return
	}

	opts := terrascale.ClientOptions{
		URL:         serverURL,
		APIKey:      apiKey,
		Token:       token,
		RegionURLs:  regionURLs,
		MaxAttempts: int(maxAttempts),
	}
	if timeoutSeconds > 0 {
		opts.Timeout = time.Duration(timeoutSeconds) * time.Second
	}

	client, err := terrascale.NewClient(opts)
	if err != nil {
		resp.Diagnostics.AddError("Unable to initialize TerraScale client", formatSDKError(err))
		return
	}

	data := &providerData{
		client:           client,
		defaultProjectID: resolveStringConfig(config.ProjectID, envProjectID),
	}

	resp.DataSourceData = data
	resp.ResourceData = data
}

func (p *TerraScaleProvider) Resources(_ context.Context) []func() resource.Resource {
	return []func() resource.Resource{
		NewDatabaseResource,
		NewCollectionResource,
	}
}

func (p *TerraScaleProvider) DataSources(_ context.Context) []func() datasource.DataSource {
	return []func() datasource.DataSource{
		NewDatabaseDataSource,
		NewCollectionDataSource,
	}
}

func resolveStringConfig(attr types.String, envName string) string {
	if !attr.IsNull() {
		return strings.TrimSpace(attr.ValueString())
	}
	return strings.TrimSpace(os.Getenv(envName))
}

func resolveAuthCredentials(apiKeyAttr, tokenAttr types.String) (string, string, string) {
	hasConfigAPIKey := !apiKeyAttr.IsNull()
	hasConfigToken := !tokenAttr.IsNull()

	if hasConfigAPIKey && hasConfigToken {
		return "", "", "Configure either api_key or token in the provider block, not both."
	}
	if hasConfigAPIKey {
		key := strings.TrimSpace(apiKeyAttr.ValueString())
		if key == "" {
			return "", "", "api_key must not be empty when set."
		}
		return key, "", ""
	}
	if hasConfigToken {
		tok := strings.TrimSpace(tokenAttr.ValueString())
		if tok == "" {
			return "", "", "token must not be empty when set."
		}
		return "", tok, ""
	}

	envKey := strings.TrimSpace(os.Getenv(envAPIKey))
	envTok := strings.TrimSpace(os.Getenv(envToken))
	if envKey != "" && envTok != "" {
		return "", "", fmt.Sprintf("Both %s and %s are set. Unset one or specify api_key/token explicitly.", envAPIKey, envToken)
	}
	if envKey == "" && envTok == "" {
		return "", "", fmt.Sprintf("Configure api_key (%s) or token (%s).", envAPIKey, envToken)
	}
	return envKey, envTok, ""
}

func resolvePositiveInt64(attr types.Int64, envName string) (int64, error) {
	if !attr.IsNull() {
		v := attr.ValueInt64()
		if v < 1 {
			return 0, fmt.Errorf("value must be at least 1, got %d", v)
		}
		return v, nil
	}
	raw := strings.TrimSpace(os.Getenv(envName))
	if raw == "" {
		return 0, nil
	}
	parsed, err := strconv.ParseInt(raw, 10, 64)
	if err != nil || parsed < 1 {
		return 0, fmt.Errorf("%s must be a positive integer", envName)
	}
	return parsed, nil
}
