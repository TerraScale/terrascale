package provider

import (
	"fmt"
	"regexp"
	"sort"
	"strings"

	terrascale "github.com/TerraScale/terrascale/sdk/go"
	"github.com/hashicorp/terraform-plugin-framework-validators/stringvalidator"
	"github.com/hashicorp/terraform-plugin-framework/schema/validator"
)

var (
	identifierRegex = regexp.MustCompile(`^[a-z][a-z0-9_]{0,62}$`)
	regionIDRegex   = regexp.MustCompile(`^[a-z0-9][a-z0-9_-]{0,62}$`)
	projectIDRegex  = regexp.MustCompile(`^[^\s/]+$`)
)

func identifierValidator() validator.String {
	return stringvalidator.RegexMatches(
		identifierRegex,
		"must match ^[a-z][a-z0-9_]{0,62}$",
	)
}

func projectIDValidator() validator.String {
	return stringvalidator.RegexMatches(
		projectIDRegex,
		"must be a non-empty project ID without whitespace or '/'",
	)
}

func regionIDValidator() validator.String {
	return stringvalidator.RegexMatches(
		regionIDRegex,
		"must be a trimmed lowercase region ID matching ^[a-z0-9][a-z0-9_-]{0,62}$",
	)
}

func isValidIdentifier(value string) bool {
	return identifierRegex.MatchString(value)
}

func isReservedFieldName(name string) bool {
	switch name {
	case "id", "createdAt", "updatedAt", "_data", "_extra":
		return true
	}
	return false
}

func formatSDKError(err error) string {
	if err == nil {
		return ""
	}
	sdkErr, ok := terrascale.AsSdkError(err)
	if !ok {
		return err.Error()
	}
	var b strings.Builder
	if sdkErr.Code != "" {
		b.WriteString(sdkErr.Code)
	} else {
		b.WriteString(string(sdkErr.Category))
	}
	if sdkErr.Message != "" {
		b.WriteString(": ")
		b.WriteString(sdkErr.Message)
	}
	if sdkErr.Status != 0 {
		fmt.Fprintf(&b, " (HTTP %d)", sdkErr.Status)
	}
	if sdkErr.RequestID != "" {
		fmt.Fprintf(&b, " [request %s]", sdkErr.RequestID)
	}
	return b.String()
}

func databaseResourceID(projectID, name string) string {
	return projectID + "/" + name
}

func collectionResourceID(projectID, database, name string) string {
	return projectID + "/" + database + "/" + name
}

func parseDatabaseImportID(raw, defaultProjectID string) (string, string, error) {
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" {
		return "", "", fmt.Errorf("import ID must not be empty; expected '<project_id>/<database>' or '<database>' when provider project_id is set")
	}
	parts := strings.Split(trimmed, "/")
	switch len(parts) {
	case 1:
		if defaultProjectID == "" {
			return "", "", fmt.Errorf("import ID %q omits project_id; use '<project_id>/<database>' or configure project_id / TERRASCALE_PROJECT_ID", raw)
		}
		if !isValidIdentifier(parts[0]) {
			return "", "", fmt.Errorf("invalid database name %q; must match ^[a-z][a-z0-9_]{0,62}$", parts[0])
		}
		return defaultProjectID, parts[0], nil
	case 2:
		projectID := strings.TrimSpace(parts[0])
		dbName := strings.TrimSpace(parts[1])
		if projectID == "" || !isValidIdentifier(dbName) {
			return "", "", fmt.Errorf("invalid import ID %q; expected '<project_id>/<database>' where database matches ^[a-z][a-z0-9_]{0,62}$", raw)
		}
		return projectID, dbName, nil
	default:
		return "", "", fmt.Errorf("invalid import ID %q; expected '<project_id>/<database>'", raw)
	}
}

func parseCollectionImportID(raw, defaultProjectID string) (string, string, string, error) {
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" {
		return "", "", "", fmt.Errorf("import ID must not be empty; expected '<project_id>/<database>/<collection>' or '<database>/<collection>' when provider project_id is set")
	}
	parts := strings.Split(trimmed, "/")
	switch len(parts) {
	case 2:
		if defaultProjectID == "" {
			return "", "", "", fmt.Errorf("import ID %q omits project_id; use '<project_id>/<database>/<collection>' or configure project_id / TERRASCALE_PROJECT_ID", raw)
		}
		dbName := strings.TrimSpace(parts[0])
		collName := strings.TrimSpace(parts[1])
		if !isValidIdentifier(dbName) || !isValidIdentifier(collName) {
			return "", "", "", fmt.Errorf("invalid import ID %q; database and collection names must match ^[a-z][a-z0-9_]{0,62}$", raw)
		}
		return defaultProjectID, dbName, collName, nil
	case 3:
		projectID := strings.TrimSpace(parts[0])
		dbName := strings.TrimSpace(parts[1])
		collName := strings.TrimSpace(parts[2])
		if projectID == "" || !isValidIdentifier(dbName) || !isValidIdentifier(collName) {
			return "", "", "", fmt.Errorf("invalid import ID %q; expected '<project_id>/<database>/<collection>' where database and collection match ^[a-z][a-z0-9_]{0,62}$", raw)
		}
		return projectID, dbName, collName, nil
	default:
		return "", "", "", fmt.Errorf("invalid import ID %q; expected '<project_id>/<database>/<collection>'", raw)
	}
}

func sortedStrings(in []string) []string {
	out := make([]string, len(in))
	copy(out, in)
	sort.Strings(out)
	return out
}
