namespace System.Runtime.CompilerServices;
public interface IUnion { object? Value { get; } }
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class)]
public sealed class UnionAttribute : Attribute { }
