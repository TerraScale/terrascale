namespace TerraScale.Apps.UIKit.Samples.Inbox;

public sealed record Conversation(string Id, string Name, string Phone, string LastText, long UpdatedAt, int Unread);

public sealed record Message(string Id, string ConversationId, string Body, bool Outgoing, long At, string? ClientId);

public sealed record Contact(string Name, string Phone);

public abstract record Screen
{
    public static readonly Screen Inbox = new InboxScreen();
}

public sealed record InboxScreen : Screen;

public sealed record ThreadScreen(string ConversationId) : Screen;

public sealed record ContactScreen(string ConversationId) : Screen;
