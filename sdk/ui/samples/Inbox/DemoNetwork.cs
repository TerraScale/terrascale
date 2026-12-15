namespace TerraScale.Apps.UIKit.Samples.Inbox;

public sealed class DemoNetwork
{
    private long clock = 1_000;
    private int nextId = 100;

    public bool Online { get; set; } = true;

    public long Now() => ++clock;

    public IReadOnlyList<Conversation> Conversations() =>
    [
        new("c1", "Ana Souza", "+55 11 91234-0001", "See you at 6", Now(), 2),
        new("c2", "Ben Ito", "+81 90 1234 0002", "Invoice attached", Now(), 0),
        new("c3", "Chloé Martin", "+33 6 12 34 00 03", "Thanks!", Now(), 1),
    ];

    public IReadOnlyList<Message> Messages(string conversationId) =>
    [
        new($"{conversationId}-1", conversationId, "Hi! Is the order ready?", false, Now(), null),
        new($"{conversationId}-2", conversationId, "Almost, packing it now.", true, Now(), null),
        new($"{conversationId}-3", conversationId, "Great, thanks", false, Now(), null),
    ];

    public Task<Message> SendAsync(Message optimistic)
    {
        var fail = !Online || optimistic.Body.Contains("fail", StringComparison.OrdinalIgnoreCase);
        return Later(700, () => fail
            ? throw new InvalidOperationException(Online ? "The server rejected the message" : "No connection")
            : optimistic with { Id = $"srv-{nextId++}", At = Now() });
    }

    public Task<Contact> SaveContactAsync(Contact contact) =>
        Later(500, () => contact.Name.Trim().Length < 2 ? throw new InvalidOperationException("Name is too short") : contact with { Name = contact.Name.Trim() });

    public Message Incoming(string conversationId, string body) => new($"srv-{nextId++}", conversationId, body, false, Now(), null);

    private static async Task<T> Later<T>(int milliseconds, Func<T> produce)
    {
        await Task.Delay(milliseconds);
        return produce();
    }
}
