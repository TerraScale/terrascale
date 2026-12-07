namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string Export = """
        export, err := posts.Export(ctx, &terrascale.ExportOptions{
            Format: terrascale.ExportNdjson,
            Where:  terrascale.Ptr(terrascale.Eq("published", true)),
            Sort:   []terrascale.SortSpec{{Field: "createdAt", Direction: terrascale.Desc}},
            Select: []string{"title", "views"},
            Limit:  terrascale.Int(20000),
        })
        if err != nil {
            return err
        }
        defer export.Close()

        fmt.Println(export.FileName, export.ContentType, export.Status)
        scanner := bufio.NewScanner(export.Body)
        for scanner.Scan() {
            var row terrascale.StoredDocument[terrascale.Document]
            if err := json.Unmarshal(scanner.Bytes(), &row); err != nil {
                return err
            }
            fmt.Println(row.ID, row.Data["title"])
        }
        return scanner.Err()
        """;
}
