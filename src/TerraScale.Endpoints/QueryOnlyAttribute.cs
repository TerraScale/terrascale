namespace TerraScale.Endpoints;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class QueryOnlyAttribute : Attribute;
