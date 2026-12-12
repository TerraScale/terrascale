namespace TerraScale.Dashboard.Runtime;

public static class PasswordPolicy
{
    public const int MinLength = 8;
    public const int MaxLength = 256;

    public static string Hint => $"Use {MinLength} to {MaxLength} characters. Avoid common passwords and simple sequences.";
}
