namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class DataModelSnippets
{
    public const string PublishWorkspace = """
        ts schema generate --preset workspace
        ts schema publish
        """;

    public const string TenantTypes = """
        {
          "personalDatabases": true,
          "types": [
            {
              "key": "person",
              "label": "Person",
              "databases": [{ "name": "main", "template": "workspace", "version": 1 }]
            },
            {
              "key": "organization",
              "label": "Organization",
              "databases": [
                { "name": "main", "environment": "production", "service": "app", "template": "workspace", "version": 1 },
                { "name": "main", "environment": "staging", "service": "app", "template": "workspace", "version": 1 }
              ]
            }
          ]
        }
        """;

    public const string Tenant = """
        { "type": "organization", "externalId": "org_42", "displayName": "Acme" }
        """;

    public const string Rollout = """
        ts schema preview --database "$DATABASE"
        ts schema apply --database "$DATABASE" --yes
        """;

    public const string S01 = """
        project
        └── database          collections replicated and backed up together
            └── collection    Schema, Schemaless or Hybrid
                └── document  JSON fields and a unique ID
        """;

    public const string S02 = """
        /databases/{database}/collections                          API key, project inferred
        /projects/{projectId}/databases/{database}/collections     any credential
        """;

    public const string S03 = """
        {
          "name": "author_id",
          "type": "Ref",
          "required": true,
          "unique": false,
          "refCollection": "authors",
          "onDelete": "Cascade",
          "defaultValue": null,
          "searchable": false
        }
        """;

    public const string S04 = """
        {
          "name": "reviews",
          "mode": "Schema",
          "fields": [
            { "name": "title", "type": "Text", "required": true, "minLength": 1, "maxLength": 200 },
            { "name": "rating", "type": "Whole", "required": true, "min": 1, "max": 5 },
            { "name": "status", "type": "Text", "allowedValues": ["draft", "published", "archived"] }
          ]
        }
        """;

    public const string S05 = """
        {
          "name": "authors",
          "mode": "Schema",
          "fields": [
            { "name": "name", "type": "Text", "required": true },
            { "name": "email", "type": "Text", "required": true, "unique": true },
            { "name": "joined_at", "type": "DateTime" }
          ]
        }
        """;

    public const string S06 = """
        {
          "name": "posts",
          "mode": "Hybrid",
          "fields": [
            { "name": "title", "type": "Text", "required": true, "searchable": true },
            { "name": "body", "type": "Text", "searchable": true },
            { "name": "views", "type": "Whole", "defaultValue": "0" },
            { "name": "rating", "type": "Real" },
            { "name": "published", "type": "Bool" },
            { "name": "meta", "type": "Json" },
            { "name": "author_id", "type": "Ref", "required": true, "refCollection": "authors", "onDelete": "Cascade" }
          ],
          "indexes": [
            { "name": "by_author_views", "fields": ["author_id", "views"] }
          ],
          "relations": [
            { "name": "author", "targetCollection": "authors", "localField": "author_id", "targetField": "id", "many": false }
          ]
        }
        """;

    public const string S07 = """
        {
          "relation": { "name": "writer", "targetCollection": "authors", "localField": "author_id", "targetField": "id", "many": false }
        }
        """;

    public const string S08 = """
        { "name": "by_source_published", "fields": ["meta.source", "published"], "unique": false }
        """;

    public const string S09 = """
        {
          "items": [
            { "name": "by_source_published", "fields": ["meta.source", "published"], "unique": false, "implicit": false },
            { "name": "email_unique", "fields": ["email"], "unique": true, "implicit": true }
          ]
        }
        """;

    public const string S10 = """
        {
          "field": { "name": "category", "type": "Text", "searchable": true }
        }
        """;

    public const string S11 = """
        {
          "id": "01JF...",
          "createdAt": "2026-12-03T10:00:10+00:00",
          "updatedAt": "2026-12-03T10:00:10+00:00",
          "data": { "title": "Hello TerraScale", "views": 42 }
        }
        """;

    public const string S12 = """
        { "status": "archived", "$unset": ["draft_notes", "meta"] }
        """;

    public const string S13 = """
        curl -s -X PATCH "$TS_URL/databases/main/collections/posts/documents/01JFPOST..." \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -H 'If-Match: "2026-12-03T10:00:10+00:00"' \
          -d '{"views": 43}'
        """;

    public const string S14 = """
        {
          "where": { "status": "draft" },
          "set": { "status": "archived", "$unset": ["draft_notes"] }
        }
        """;

    public const string S15 = """
        { "matched": 12, "affected": 12, "ids": ["01JF...", "01JF..."] }
        """;

    public const string S16 = """
        { "code": "unique_violation", "message": "A document with this unique value already exists." }
        """;
}
