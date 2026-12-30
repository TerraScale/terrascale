using System.Text;
using System.Text.Json;
using TerraScale.Guest;

public static partial class App
{
    const string ReviewQueue = "regions_review";
    const string ExportQueue = "regions_exports";

    static void ArchiveBoard(string term)
    {
        if (Host.Crypto.Random(12) is not BytePayload bytes) { Record(21,"Random ID unavailable"); return; }
        var id = Convert.ToHexStringLower(bytes.Bytes);
        var work = new Work(id, Now + 900);
        if (Host.Db.GetMany(Board, ["note0","note1","note2","note3","note4"]) is not IReadOnlyList<Document?> docs)
        {
            Record(3,"Read unavailable");
            return;
        }
        var copies = new List<Archive>();
        foreach (var doc in docs)
            if (doc?.Decode(BoardJson.Default.BoardNote) is BoardNote note)
                copies.Add(new Archive(id, note.Text, [note.X + 1, note.Y + 1, note.Color + 1], work.Expires, false));
        Record(3,$"{copies.Count} saved items");
        copies.Add(new Archive(id, "Board snapshot", [1,1,1], work.Expires, false));
        if (Host.Db.Insert(Activity, work, Types.Work, id) is not Document ticket)
        {
            Record(5,"Archive reservation failed");
            return;
        }
        var filter = DbFilter.Eq("batch", id);
        if (Host.Db.BulkInsert(Archives, copies.ToArray(), Types.ArchiveArray) is not BulkInsertResponse inserted ||
            Host.Db.BulkUpdate(Archives, filter, new Approval(true), Types.Approval) is not BulkCountResponse updated)
        {
            Record(7,"Could not archive this layout");
            return;
        }
        Record(7,$"{inserted.Count} entries saved · {updated.Count} marked ready");
        var pages = 0;
        string? cursor = null;
        do
        {
            if (Host.Db.Query(Archives, new DbQuery().Where(filter).Limit(1).Cursor(cursor)) is not DocumentPage page)
            {
                Record(4,"Could not read the archive");
                return;
            }
            cursor = page.NextCursor;
            if (page.Items.Count > 0) pages++;
        } while (!string.IsNullOrEmpty(cursor) && pages <= copies.Count);
        Record(4,$"{pages} pages in this layout");
        var count = Host.Db.Count(Archives) switch
        {
            CountMetric c => $"{c.Count} entries",
            HostError e => e.Code
        };
        var search = Host.Db.Search(Archives, term.Length == 0 ? "board" : term, 5) switch
        {
            DocumentPage hits => $"{hits.Items.Count} text matches",
            HostError e => e.Code
        };
        var similar = Host.Db.VectorSearch(Archives, "layout", copies[0].Layout, 5) switch
        {
            VectorMatches hits => $"{hits.Items.Count} nearby layouts",
            HostError e => e.Code
        };
        Record(9,$"{count} · {search} · {similar}");
        if (Host.Db.Update(Activity, id, new Approval(true), Types.Approval, expectedUpdatedAt:ticket.UpdatedAt) is not Document)
        {
            Record(6,"Reservation changed");
            return;
        }
        Record(6,"Archive reservation confirmed");
        Record(5,"Saved " + id[..8]);
        var queued = Host.Queues.Send(ReviewQueue, work, Types.Work);
        Record(15,queued switch
        {
            QueueSendResponse sent => "Awaiting review · " + sent.Id,
            HostError error => error.Code
        });
        Record(8,"Review quota reserved");
        Record(24, Apps.PurgeCache(["board"],[]) switch
        {
            HostRawOk => "Summary cache cleared",
            HostError error => error.Code
        });
    }

    static void Review(string decision)
    {
        if (Host.Queues.Receive(ReviewQueue,1,30) is not QueueMessageBatch { Messages.Count: > 0 } batch)
        {
            Record(15,"No pending export");
            return;
        }
        var item = batch.Messages[0];
        if (Host.Queues.Extend(ReviewQueue,item.Id,item.Lease,60) is not QueueExtendResponse extended)
        {
            Record(15,"Lease extension failed");
            return;
        }
        if (decision == "reject" || item.DecodePayload(Types.Work) is not Work work || work.Expires <= Now)
        {
            Record(15,Host.Queues.DeadLetter(ReviewQueue,item.Id,extended.Lease,"Export declined or expired") switch
            {
                QueueDeadLetterResponse result => result.DeadLettered ? "Rejected and moved to dead letters" : "Already reviewed",
                HostError error => error.Code
            });
            return;
        }
        if (decision == "later")
        {
            Record(15,Host.Queues.Retry(ReviewQueue,item.Id,extended.Lease,1,"Review deferred") switch
            {
                QueueRetryResponse result => result.Retried ? "Review deferred · retry scheduled" : "Retry limit reached",
                HostError error => error.Code
            });
            return;
        }
        if (Host.Jobs.Schedule("on_job", work, Types.Work, delaySeconds:8, dedupeKey:work.Id, maxAttempts:3) is not JobScheduled job)
        {
            Record(17,"Could not schedule export");
            return;
        }
        if (Host.Db.Upsert(Activity,"scheduled",new Scheduled(job.Id,work.Expires),Types.Scheduled) is HostError failure)
            Record(17,failure.Code);
        else Record(17,Host.Jobs.Get(job.Id) switch
        {
            JobInfo info => info.State + " · " + job.Id,
            HostError error => error.Code
        });
        Record(15,Host.Queues.Ack(ReviewQueue,item.Id,extended.Lease) switch
        {
            QueueAckResponse result => result.Acked ? "Lease extended · approved" : "Lease expired",
            HostError error => error.Code
        });
    }

    static void Cancel()
    {
        if (Host.Db.Get(Activity,"scheduled") is Document doc && doc.Decode(Types.Scheduled) is Scheduled job)
        {
            Record(17,Host.Jobs.Cancel(job.JobId) switch
            {
                JobCancelled result => result.Cancelled ? "Cancelled" : "No longer pending",
                HostError error => error.Code
            });
            if (Host.Db.Delete(Activity,"scheduled",doc.UpdatedAt) is HostError failure) Host.Log.Info(failure.Code);
        }
        else Record(17,"No scheduled export");
    }

    public static int Export() => AppRuntime.RunJob(Types.Work, work =>
    {
        if (work.Expires <= Now) return BackgroundOk.Value;
        if (Host.Db.Query(Archives,new DbQuery().Where(DbFilter.Eq("batch",work.Id)).Limit(6)) is not DocumentPage page)
            return new BackgroundFailure("Archive unavailable");
        var lines = new List<Archive>();
        foreach (var row in page.Items)
            if (row.Decode(Types.Archive) is Archive { Ready:true } entry) lines.Add(entry);
        var data = JsonSerializer.SerializeToUtf8Bytes(lines.ToArray(),Types.ArchiveArray);
        if (Host.Crypto.Hash("sha256",data) is not BytePayload digest) return new BackgroundFailure("Hash failed");
        var hash = Convert.ToHexStringLower(digest.Bytes);
        var key = "exports/" + hash + ".json";
        var receipt = Encoding.UTF8.GetBytes($"<export><digest Id=\"board\">{hash}</digest></export>");
        const string algorithm = "rsa-pkcs1-sha256";
        if (Host.Crypto.Certificate(Certificate) is not CertificateInfo cert ||
            Host.Crypto.Sign(Certificate,algorithm,data) is not BytePayload signature ||
            Host.Crypto.Verify(Certificate,algorithm,signature.Bytes,data) is not VerifyOutcome { Valid:true } ||
            Host.Crypto.SignXml(Certificate,"board","rsa-sha256",receipt) is not XmlSigned xml ||
            Host.Crypto.Hmac(Signing,"sha256",Encoding.UTF8.GetBytes(key)) is not BytePayload mac)
        {
            Record(21,"Signing failed · check the app certificate and secret");
            return new BackgroundFailure("Export signing failed");
        }
        Record(21,"Signature verified · certificate through " + cert.NotAfter);
        if (Files.Put(key,data,"application/json") is not FileObject ||
            Files.Put(key+".xml",xml.SignedXml,"application/xml") is not FileObject ||
            Files.Head(key) is not FileObject file || Files.Get(key,0,16) is not FileDownload preview)
            return new BackgroundFailure("File storage failed");
        var url = "/regions/export?hash=" + hash + "&sig=" + Convert.ToHexStringLower(mac.Bytes);
        Record(13,$"{file.SizeBytes} bytes · {preview.Body.Length} preview bytes",url);
        Record(17,"Rendered " + hash[..8]);
        return Host.Queues.Send(ExportQueue,work,Types.Work,dedupeKey:work.Id) switch
        {
            QueueSendResponse => BackgroundOk.Value,
            HostError error => new BackgroundFailure(error.Code)
        };
    });

    public static int Consume() => AppRuntime.RunQueue(message =>
    {
        if (message.DecodePayload(Types.Work) is not Work work) return new BackgroundFailure("Invalid notification");
        if (work.Expires <= Now) return BackgroundOk.Value;
        if (Host.Realtime.Publish("regions","export-ready") is HostError error) return new BackgroundFailure(error.Code);
        Record(16,"Published " + work.Id[..8] + " · attempt " + message.Attempt);
        return BackgroundOk.Value;
    });

    static AppResponse Download(AppRequest r)
    {
        var hash = r.QueryParam("hash");
        var sig = r.QueryParam("sig");
        if (hash.Length != 64 || sig.Length != 64 || !hash.All(char.IsAsciiHexDigit) || !sig.All(char.IsAsciiHexDigit))
            return AppResponse.BadRequest();
        var key = "exports/" + hash + ".json";
        if (!Host.Crypto.VerifyHmacHex(Signing, "sha256", Encoding.UTF8.GetBytes(key), sig))
            return AppResponse.Forbidden();
        if (r.QueryParam("receipt") == "1") key += ".xml";
        if (Files.Head(key) is not FileObject file || DateTimeOffset.Parse(file.UpdatedAt).ToUnixTimeSeconds() + 900 <= Now)
            return AppResponse.NotFound();
        if (r.Method == "HEAD") return AppResponse.Bytes(ReadOnlyMemory<byte>.Empty, file.ContentType).WithHeader("X-File-Bytes",file.SizeBytes.ToString());
        var range = r.Header("Range");
        long start = 0, end = file.SizeBytes - 1;
        if (range != null)
        {
            var pair = range.Split('=');
            if (pair.Length != 2 || pair[0] != "bytes") return AppResponse.Text("Invalid range",416);
            var bounds = pair[1].Split('-');
            if (bounds.Length != 2 || !long.TryParse(bounds[0],out start) ||
                bounds[1] != "" && !long.TryParse(bounds[1],out end) || start < 0 || end < start || start >= file.SizeBytes)
                return AppResponse.Text("Invalid range",416);
            end = Math.Min(end,file.SizeBytes-1);
        }
        if (Files.Get(key,start,end-start+1) is not FileDownload download) return AppResponse.NotFound();
        var response = AppResponse.Bytes(download.Body,file.ContentType,range == null ? 200 : 206)
            .WithHeader("Content-Disposition","attachment").WithHeader("Accept-Ranges","bytes");
        if (range != null) response.WithHeader("Content-Range",$"bytes {start}-{end}/{file.SizeBytes}");
        return response;
    }

    static BackgroundOutcome CleanFiles(long cutoff)
    {
        int removed = 0;
        string? cursor = null;
        do
        {
            if (Files.List(limit:100,cursor:cursor) is not FileObjectPage page) return new BackgroundFailure("Could not list files");
            foreach (var file in page.Items)
                if (DateTimeOffset.Parse(file.UpdatedAt).ToUnixTimeSeconds()+900 <= cutoff)
                {
                    if (Files.Delete(file.Key) is HostError error) return new BackgroundFailure(error.Code);
                    removed++;
                }
            cursor = page.NextCursor;
        } while (!string.IsNullOrEmpty(cursor) && removed < 400);
        Record(18,$"{removed} files removed at {DateTimeOffset.FromUnixTimeSeconds(cutoff):HH:mm} UTC");
        return BackgroundOk.Value;
    }
}
