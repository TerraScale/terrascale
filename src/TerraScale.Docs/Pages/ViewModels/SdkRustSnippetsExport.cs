namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string Export = """
        let posts = db.collection::<Post>("posts");

        let options = CollectionExportOptions {
            filter: Some(Filter::eq("published", true)),
            sort: vec![SortSpec::desc("createdAt")],
            select: vec!["title".into(), "views".into()],
            limit: Some(20_000),
            ..CollectionExportOptions::default()
        };

        let download = posts.export(CollectionExportOptions { format: CollectionExportFormat::Ndjson, ..options.clone() }).await?;
        println!("{} {} {:?}", download.status(), download.content_type(), download.file_name());
        let ndjson = download.text().await?;
        for line in ndjson.lines().filter(|line| !line.is_empty()) {
            let document: StoredDocument<Post> = serde_json::from_str(line)
                .map_err(|err| SdkError::parse_error(err.to_string()))?;
            println!("{} {}", document.id, document.data.title);
        }

        let download = posts.export(CollectionExportOptions { format: CollectionExportFormat::Json, ..options }).await?;
        let bytes = download.bytes().await?;
        let documents: Vec<StoredDocument<Post>> = serde_json::from_slice(&bytes)
            .map_err(|err| SdkError::parse_error(err.to_string()))?;
        println!("{} documents, {} bytes", documents.len(), bytes.len());
        """;
}
