namespace TerraScale.Docs.Pages.ViewModels;

internal static class FilesSnippets
{
    public const string S01 = """
        { "id": "01JFBKT...", "projectId": "01JFPROJ...", "name": "avatars", "createdAt": "2026-12-03T10:05:00+00:00" }
        """;

    public const string S02 = """
        curl -s -X PUT "$TS_URL/buckets/avatars/objects/users/ada.png" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: image/png' \
          -H 'If-None-Match: *' \
          --data-binary @ada.png
        """;

    public const string S03 = """
        curl -s -X PUT "$TS_URL/buckets/avatars/objects/users/ada.png" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: image/png' \
          --data-binary @ada.png
        """;

    public const string S04 = """
        {
          "id": "01JFOBJ...",
          "bucketId": "01JFBKT...",
          "key": "users/ada.png",
          "contentType": "image/png",
          "sizeBytes": 48213,
          "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
          "updatedAt": "2026-12-03T10:05:10+00:00"
        }
        """;

    public const string S05 = """
        curl -s "$TS_URL/buckets/avatars/objects/users/ada.png" \
          -H "Authorization: Bearer $TS_KEY" \
          -o ada.png
        """;

    public const string S06 = """
        curl -s -o /dev/null -w '%{http_code}\n' \
          "$TS_URL/buckets/avatars/objects/users/ada.png" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'If-None-Match: "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"'
        """;

    public const string S07 = """
        curl -s "$TS_URL/buckets/avatars/objects/videos/intro.mp4" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Range: bytes=0-1048575' \
          -o intro.part
        """;

    public const string S08 = """
        curl -s "$TS_URL/buckets/avatars/objects?prefix=users/&limit=100" \
          -H "Authorization: Bearer $TS_KEY"
        """;

    public const string S09 = """
        curl -s -X DELETE "$TS_URL/buckets/avatars/objects/users/ada.png" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'If-Match: "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"'
        """;

    public const string Copy = """
        curl -s "$TS_URL/buckets/avatars/copy" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"sourceKey":"users/ada.png","key":"archive/ada.png","ifMatch":"\"9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08\"","ifNoneMatch":"*"}'
        """;

    public const string UploadLink = """
        curl -s "$TS_URL/buckets/avatars/links" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"method":"PUT","key":"users/ada.png","contentType":"image/png","maxBytes":5000000,"expiresIn":300}'
        """;

    public const string UseLink = """
        await fetch(link.url, { method: link.method, headers: link.headers, body: file })
        """;

    public const string S10 = """
        sha256sum ada.png
        """;
}
