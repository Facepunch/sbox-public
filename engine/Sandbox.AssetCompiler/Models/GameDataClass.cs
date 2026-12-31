namespace Sandbox.AssetCompiler;

/// <summary>What a kind of game data or break command that models can have has in it, as game code or a .fgd file defines it.</summary>
/// <param name="Name">What models call it ("prop_data").</param>
public sealed record GameDataClass( string Name, IReadOnlyList<GameDataVariable> Variables )
{
	/// <summary>The list a model has every one of these in. Null when it has one, under the class's name.</summary>
	public string List { get; init; }

	/// <summary>Only for the editor: compiled models don't have it.</summary>
	public bool IsLeftOut { get; init; }
}

/// <summary>What a variable is resized with along with a model.</summary>
public enum GameDataScaling
{
	None,

	/// <summary>It's in the model's space.</summary>
	Model,

	/// <summary>It's relative to the bone the same data names.</summary>
	Bone,
}

/// <param name="Type">Its .fgd type ("resource:vmdl").</param>
/// <param name="Default">Its default the way a .fgd file has it ("0 0 1").</param>
public sealed record GameDataVariable( string Name, string Type, string Default = "" )
{
	/// <summary>Left out of compiled models when it's at its default, as it can be nothing.</summary>
	public bool IsNullable { get; init; }

	public GameDataScaling Scaling { get; init; }
}
