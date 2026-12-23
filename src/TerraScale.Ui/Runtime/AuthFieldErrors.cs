namespace TerraScale.Ui.Runtime;

public sealed record AuthFieldErrors(string? Name = null, string? Email = null, string? Password = null, string? Confirm = null, string? Code = null)
{
    public static AuthFieldErrors None { get; } = new();

    public bool Any => First is not null;

    public string? First =>
        Name is not null ? "name"
        : Email is not null ? "email"
        : Password is not null ? "password"
        : Confirm is not null ? "confirm"
        : Code is not null ? "code"
        : null;
}
