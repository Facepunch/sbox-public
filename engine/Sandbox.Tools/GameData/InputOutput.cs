namespace Editor;

public enum InputOutputType
{
	Invalid = -1,
	Void,
	Int,
	Bool,
	String,
	Float,
	Vector,
	EHandle,
	Color,
	Script
}

/// <summary>
/// Represents a variable
/// </summary>
public partial class InputOutputBase
{
	public string Name { get; set; }
	public string Description { get; set; }
	public InputOutputType Type { get; set; } // TODO: Use C# Type?
}

public partial class Input : InputOutputBase { }
public partial class Output : InputOutputBase { }
