namespace TerraScale.Ui.Runtime;

public static class FirstRunContract
{
    public const string Header = "X-TerraScale-First-Run";
    public const string Enabled = "1";
    public const string ProjectExistsCode = "personal_project_exists";
    public const string DatabaseExistsCode = "first_database_exists";

    public static bool Requested(IHeaderDictionary headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        return string.Equals(headers[Header].ToString(), Enabled, StringComparison.Ordinal);
    }
}
