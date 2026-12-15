namespace TerraScale.Sdk;

public readonly union InsertDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<InsertDocumentOutcome>
{
    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<GetDocumentOutcome>
{
    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<UpdateDocumentOutcome>
{
    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpsertDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<UpsertDocumentOutcome>
{
    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CountDocumentsOutcome(long, ApiFailure) : ISdkOutcome<CountDocumentsOutcome>
{
    static CountDocumentsOutcome ISdkOutcome<CountDocumentsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InsertTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<InsertTypedDocumentOutcome<T>>
{
    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<GetTypedDocumentOutcome<T>>
{
    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<UpdateTypedDocumentOutcome<T>>
{
    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpsertTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<UpsertTypedDocumentOutcome<T>>
{
    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union QueryTypedDocumentsOutcome<T>(TypedQueryPage<T>, ApiFailure) : ISdkOutcome<QueryTypedDocumentsOutcome<T>>
{
    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SearchTypedDocumentsOutcome<T>(TypedQueryPage<T>, ApiFailure) : ISdkOutcome<SearchTypedDocumentsOutcome<T>>
{
    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FirstDocumentOutcome(StoredDocument, NoDocumentFound, ApiFailure);

public readonly union FirstTypedDocumentOutcome<T>(TypedDocument<T>, NoDocumentFound, ApiFailure);
