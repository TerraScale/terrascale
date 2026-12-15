namespace TerraScale.Ui.Runtime;

public interface IAuthPageProtector
{
    string Protect(string state);
    string? Read(string value);
}
