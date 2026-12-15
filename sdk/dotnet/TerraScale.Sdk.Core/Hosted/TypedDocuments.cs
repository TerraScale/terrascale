#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Sdk;

namespace TerraScale.Apps;

public sealed record Document<T>(string Collection, string Id, string UpdatedAt, T Data);

public sealed class Documents<T>
{
    internal Documents(string collection, bool hasMore, string? next, IReadOnlyList<Document<T>> rows, IReadOnlyList<UndecodableDocument> undecodable)
    {
        Collection = collection;
        HasMore = hasMore;
        Next = next;
        Rows = rows;
        Undecodable = undecodable;
    }

    public string Collection { get; }
    public bool HasMore { get; }
    public string? Next { get; }
    public IReadOnlyList<Document<T>> Rows { get; }
    public IReadOnlyList<UndecodableDocument> Undecodable { get; }
}

public readonly union DocumentLookup<T>(Document<T>, NoDocumentFound, UndecodableDocument);

public static class TypedDocumentExtensions
{
    extension(DocumentQuery)
    {
        public static DocumentQuery For<T>() => DocumentQuery.From(TypedDocumentCodec.CollectionOf<T>());
    }

    extension(Response)
    {
        public static Response Find<T>(string id) => Response.Find(TypedDocumentCodec.CollectionOf<T>(), id);
    }

    extension(Response response)
    {
        public Response Insert<T>(string id, T value) =>
            response.Insert(TypedDocumentCodec.CollectionOf<T>(), id, TypedDocumentCodec.Write(value));

        public Response Insert<T>(string collection, string id, T value) =>
            response.Insert(collection, id, TypedDocumentCodec.Write(value));

        public Response Replace<T>(Document<T> current, T value)
        {
            ArgumentNullException.ThrowIfNull(current);
            return response.Replace(current.Collection, current.Id, current.UpdatedAt, TypedDocumentCodec.Write(value));
        }

        public Response Update<T>(Document<T> current, T value)
        {
            ArgumentNullException.ThrowIfNull(current);
            return response.Update(current.Collection, current.Id, current.UpdatedAt, TypedDocumentCodec.Write(value));
        }

        public Response Delete<T>(Document<T> current)
        {
            ArgumentNullException.ThrowIfNull(current);
            return response.Delete(current.Collection, current.Id, current.UpdatedAt);
        }
    }

    extension(Documents documents)
    {
        public Documents<T> As<T>() => TypedDocumentCodec.Read<T>(documents, TerraScaleCodecRegistry.Resolve<T>());
    }

    extension(Request request)
    {
        public Documents<T>? Read<T>()
        {
            var collection = TypedDocumentCodec.CollectionOf<T>();
            if (request.Results is { } results)
            {
                foreach (var set in results)
                {
                    if (string.Equals(set.Collection, collection, StringComparison.Ordinal))
                    {
                        return set.As<T>();
                    }
                }
            }
            return null;
        }

        public Documents<T>? Read<T>(int index) =>
            request.Results is { } results && (uint)index < (uint)results.Count ? results[index].As<T>() : null;

        public DocumentLookup<T> Find<T>(string id)
        {
            ArgumentException.ThrowIfNullOrEmpty(id);
            var collection = TypedDocumentCodec.CollectionOf<T>();
            if (request.Results is { } results)
            {
                foreach (var set in results)
                {
                    if (!string.Equals(set.Collection, collection, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    foreach (var row in set.Rows)
                    {
                        if (string.Equals(row.Id, id, StringComparison.Ordinal))
                        {
                            return TypedDocumentCodec.Decode(collection, row, TerraScaleCodecRegistry.Resolve<T>());
                        }
                    }
                }
            }
            return new NoDocumentFound(collection);
        }
    }
}

internal static class TypedDocumentCodec
{
    public static string CollectionOf<T>() =>
        TerraScaleCodecRegistry.TryGetCollectionName<T>(out var name)
            ? name
            : throw new InvalidOperationException(
                $"No collection name is registered for '{typeof(T).Name}'. Add [TerraScaleCollection(\"name\")] to the type or pass the collection name.");

    public static string Write<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var json = JsonSerializer.SerializeToUtf8Bytes(value, TerraScaleCodecRegistry.Resolve<T>());
        var start = json.AsSpan().TrimStart(" \t\r\n"u8);
        if (start.IsEmpty || start[0] != (byte)'{')
        {
            throw new ArgumentException($"Store '{typeof(T).Name}' as a JSON object.", nameof(value));
        }
        return Encoding.UTF8.GetString(json);
    }

    public static Documents<T> Read<T>(Documents documents, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var rows = new List<Document<T>>(documents.Rows.Count);
        List<UndecodableDocument>? undecodable = null;
        foreach (var row in documents.Rows)
        {
            switch (Decode(documents.Collection, row, typeInfo))
            {
                case Document<T> typed:
                    rows.Add(typed);
                    break;
                case UndecodableDocument failure:
                    (undecodable ??= []).Add(failure);
                    break;
                case NoDocumentFound:
                    break;
            }
        }
        return new Documents<T>(documents.Collection, documents.HasMore, documents.Next, rows, undecodable ?? []);
    }

    public static DocumentLookup<T> Decode<T>(string collection, Document row, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return row.Data.Deserialize(typeInfo) is { } data
                ? new Document<T>(collection, row.Id, row.UpdatedAt, data)
                : new UndecodableDocument(row.Id, "The document is null.");
        }
        catch (JsonException error)
        {
            return new UndecodableDocument(row.Id, error.Message);
        }
    }
}
