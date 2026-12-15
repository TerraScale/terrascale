using NetWasm.UI;
using NetWasm.UI.Reactive;
using static NetWasm.UI.Html;
using UiNode = NetWasm.UI.Node;

namespace TerraScale.Apps.UIKit.Samples.Inbox;

public sealed class InboxApp : Component
{
    private static readonly string[] IncomingTexts = ["Are you open tomorrow?", "Payment sent", "Can you call me?", "👍", "Where is my order?"];

    private readonly DemoNetwork network = new();
    private readonly LiveCollection<string, Conversation> conversations;
    private readonly Dictionary<string, LiveCollection<string, Message>> threads = [];
    private readonly DraftStore<string> drafts = new();
    private readonly NavStack<Screen> nav = new(Screen.Inbox);
    private readonly Selection<string> selection = new();
    private readonly Signal<bool> online = new(true);
    private int tick;
    private bool opening;

    public InboxApp()
    {
        conversations = new LiveCollection<string, Conversation>(c => c.Id, new LiveCollectionOptions<string, Conversation>
        {
            Sort = (a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt),
            IsNewer = (incoming, current) => incoming.UpdatedAt >= current.UpdatedAt,
        });
        conversations.ApplySnapshot(network.Conversations());
        selection.Changed += Open;
        nav.Navigated += screen =>
        {
            if (screen is InboxScreen && !opening)
            {
                selection.Clear();
            }
        };
    }

    protected override UiNode Build()
    {
        SetInterval(Incoming, 7000);
        return Div(Class("inbox"), Attr("data-screen", () => nav.Current switch
        {
            InboxScreen => "list",
            ThreadScreen => "thread",
            _ => "contact",
        }),
            El("aside", Class("inbox-list"),
                Header(Class("inbox-list-header"),
                    H2("Chats"),
                    Span(Class("inbox-drafts"), Text(() => drafts.Count == 0 ? string.Empty : $"{drafts.Count} draft(s)")),
                    Button(Type("button"), Class("inbox-toggle"), Attr("aria-pressed", () => online.Value ? "false" : "true"), OnClick(ToggleOnline),
                        Text(() => online.Value ? "Go offline" : "Go online"))),
                UIKitHtml.StatusLine(() => conversations.Status, () => conversations.PendingCount),
                new ListView<string, Conversation>
                {
                    Source = conversations,
                    Selection = selection,
                    Label = "Conversations",
                    Item = ConversationRow,
                    Empty = () => UIKitHtml.EmptyState("No chats yet", "New WhatsApp conversations appear here."),
                }),
            Main(Class("inbox-detail"),
                new NavBar<Screen>
                {
                    Stack = nav,
                    Title = TitleFor,
                    Actions = screen => screen is ThreadScreen thread
                        ? Button(Type("button"), Class("uk-link"), OnClick(() => nav.Push(new ContactScreen(thread.ConversationId))), "Contact")
                        : Span(),
                },
                nav.View(RenderScreen)));
    }

    private UiNode ConversationRow(Row<string, Conversation> row) =>
        Div(Class("chat-row"),
            Div(Class("chat-row-top"),
                Strong(Text(() => row.Value.Name)),
                Span(Class("chat-unread"), Attr("data-count", () => row.Value.Unread.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    Text(() => row.Value.Unread == 0 ? string.Empty : row.Value.Unread.ToString(System.Globalization.CultureInfo.InvariantCulture)))),
            P(Class("chat-row-last"), Text(() => drafts.HasDraft(row.Key) ? "Draft: " + drafts.For(row.Key).Value : row.Value.LastText)),
            UIKitHtml.RowBadge(row));

    private string TitleFor(Screen screen) => screen switch
    {
        ThreadScreen thread => conversations.Find(thread.ConversationId)?.Value.Name ?? "Chat",
        ContactScreen => "Contact",
        _ => "Inbox",
    };

    private UiNode RenderScreen(Screen screen) => screen switch
    {
        ThreadScreen thread => ThreadView(thread.ConversationId),
        ContactScreen contact => ContactView(contact.ConversationId),
        _ => UIKitHtml.EmptyState("Select a chat", "Messages you send appear immediately and confirm when the server answers."),
    };

    private UiNode ThreadView(string conversationId)
    {
        var messages = Thread(conversationId);
        return Section(Class("thread"),
            Ol(Class("thread-messages"), Attr("aria-live", "polite"),
                messages.Each(row => Li(
                    Class(row.Peek().Outgoing ? "bubble bubble-out" : "bubble bubble-in"),
                    UIKitHtml.StateAttr(row),
                    P(Text(() => row.Value.Body)),
                    UIKitHtml.RowBadge(row,
                        () => Resend(conversationId, row.Key),
                        () => Discard(conversationId, row.Key))))),
            new Composer
            {
                Text = () => drafts.For(conversationId),
                OnSend = body => Send(conversationId, body),
                Placeholder = "Message",
            });
    }

    private UiNode ContactView(string conversationId)
    {
        var current = conversations.Find(conversationId)?.Peek();
        if (current is null)
        {
            return UIKitHtml.EmptyState("Contact not found");
        }

        var draft = new Draft<Contact>(new Contact(current.Name, current.Phone))
            .Rule(c => c.Name.Trim().Length == 0 ? "Enter a name" : null)
            .Rule(c => c.Phone.Count(char.IsDigit) < 8 ? "Enter a phone number with at least 8 digits" : null);
        return Html.Form(Class("contact"),
            OnSubmit(e => { _ = SaveContact(conversationId, draft); }),
            Label(Class("field"), Span("Name"), Input(Type("text"), Spread(draft.BindText(c => c.Name, (c, v) => c with { Name = v })))),
            Label(Class("field"), Span("Phone"), Input(Type("tel"), Spread(draft.BindText(c => c.Phone, (c, v) => c with { Phone = v })))),
            P(Class("field-error"), Attr("role", "alert"), Text(() => draft.ShownError ?? draft.SubmitError ?? string.Empty)),
            When(() => draft.HasConflict, () => Div(Class("conflict"), Attr("role", "alert"),
                Span(Text(() => $"Changed elsewhere to “{draft.Incoming?.Name}”.")),
                Button(Type("button"), Class("uk-link"), OnClick(draft.AcceptIncoming), "Use theirs"),
                Button(Type("button"), Class("uk-link"), OnClick(draft.KeepMine), "Keep mine"))),
            Div(Class("contact-actions"),
                Button(Type("submit"), Disabled(() => !draft.IsDirty || draft.IsSubmitting), Text(() => draft.IsSubmitting ? "Saving" : "Save")),
                Button(Type("button"), Disabled(() => !draft.IsDirty), OnClick(draft.Reset), "Reset"),
                Button(Type("button"), Class("uk-link"), OnClick(() => draft.Rebase(draft.Original with { Name = draft.Original.Name + " (edited elsewhere)" })), "Simulate remote edit")));
    }

    private LiveCollection<string, Message> Thread(string conversationId)
    {
        if (!threads.TryGetValue(conversationId, out var messages))
        {
            messages = new LiveCollection<string, Message>(m => m.Id, new LiveCollectionOptions<string, Message>
            {
                Sort = (a, b) => a.At.CompareTo(b.At),
                CorrelationId = m => m.ClientId,
            });
            messages.ApplySnapshot(network.Messages(conversationId));
            threads[conversationId] = messages;
        }

        return messages;
    }

    private void Open(string? conversationId)
    {
        if (conversationId is null)
        {
            return;
        }

        opening = true;
        nav.Reset(Screen.Inbox);
        opening = false;
        nav.Push(new ThreadScreen(conversationId));
        if (conversations.Find(conversationId)?.Peek().Unread > 0)
        {
            var current = conversations.Find(conversationId)!.Peek();
            conversations.ApplyChange(LiveChange<string, Conversation>.Upsert(conversationId, current with { Unread = 0 }));
        }
    }

    private void Send(string conversationId, string body)
    {
        var messages = Thread(conversationId);
        var mutation = messages.Insert(clientId => new Message("tmp-" + clientId, conversationId, body, true, network.Now(), clientId));
        _ = Deliver(conversationId, messages, mutation);
    }

    private void Resend(string conversationId, string key)
    {
        var messages = Thread(conversationId);
        if (messages.MutationFor(key) is { } mutation && messages.Retry(mutation))
        {
            _ = Deliver(conversationId, messages, mutation);
        }
    }

    private void Discard(string conversationId, string key)
    {
        var messages = Thread(conversationId);
        if (messages.MutationFor(key) is { } mutation)
        {
            messages.Discard(mutation);
        }
    }

    private async Task Deliver(string conversationId, LiveCollection<string, Message> messages, Mutation<string, Message> mutation)
    {
        var preview = conversations.Update(conversationId, c => c with { LastText = mutation.Value!.Body, UpdatedAt = network.Now() });
        var sent = await messages.CommitAsync(mutation, async (pending, _) =>
        {
            var saved = await network.SendAsync(pending.Value!);
            messages.ApplyChange(LiveChange<string, Message>.Upsert(saved.Id, saved));
            return saved;
        });
        if (preview is null)
        {
            return;
        }

        if (sent)
        {
            conversations.Confirm(preview);
        }
        else
        {
            conversations.Fail(preview, mutation.Error ?? "Not sent");
        }
    }

    private async Task SaveContact(string conversationId, Draft<Contact> draft)
    {
        if (await draft.SubmitAsync((contact, _) => network.SaveContactAsync(contact))
            && conversations.Find(conversationId)?.Peek() is { } conversation)
        {
            conversations.ApplyChange(LiveChange<string, Conversation>.Upsert(conversationId,
                conversation with { Name = draft.Original.Name, Phone = draft.Original.Phone }));
        }
    }

    private void ToggleOnline()
    {
        online.Value = !online.Peek();
        network.Online = online.Peek();
        conversations.SetStatus(online.Peek() ? LiveStatus.Live : LiveStatus.Offline);
    }

    private void Incoming()
    {
        if (!online.Peek())
        {
            return;
        }

        var all = conversations.Peek();
        if (all.Count == 0)
        {
            return;
        }

        var target = all[tick++ % all.Count].Peek();
        var body = IncomingTexts[tick % IncomingTexts.Length];
        var message = network.Incoming(target.Id, body);
        if (threads.TryGetValue(target.Id, out var messages))
        {
            messages.ApplyChange(LiveChange<string, Message>.Upsert(message.Id, message));
        }

        var open = selection.Peek() == target.Id;
        conversations.ApplyChange(LiveChange<string, Conversation>.Upsert(target.Id,
            target with { LastText = body, UpdatedAt = network.Now(), Unread = open ? 0 : target.Unread + 1 }));
    }
}
