/// <summary>
/// Marks a static void method taking a <see cref="ContextMenuBuilder"/> that contributes
/// options to the Inspector's right-click menu. Providers run locally when the menu opens.
/// </summary>
[AttributeUsage( AttributeTargets.Method, Inherited = false )]
public sealed class ContextMenuAttribute : Attribute
{
	/// <summary>
	/// Providers with lower orders run first. Options within a provider keep insertion order.
	/// </summary>
	public int Order { get; set; }
}
