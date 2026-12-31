using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.ModelMeshes;

namespace Sandbox.AssetCompiler.Models;

/// <summary>A mesh of a model that's compiled, and what it's drawn in.</summary>
/// <param name="node">The node it's from.</param>
/// <param name="name">What body groups and levels of detail call it.</param>
/// <param name="mesh">What it's compiled from.</param>
sealed class BuiltMesh( ModelNode node, string name, ModelMesh mesh )
{
	public const int AllLevels = 255;

	public ModelNode Node => node;

	public string Name => name;

	public ModelMesh Mesh => mesh;

	/// <summary>Null when it couldn't be.</summary>
	public CompiledMesh Compiled { get; set; }

	/// <summary>Where it is in the model's file, for its control block.</summary>
	public Kv3ObjectValue Blocks { get; set; }

	/// <summary>The choices of body groups that show it, a bit for each.</summary>
	public ulong Choices { get; set; } = ulong.MaxValue;

	/// <summary>The levels of detail that have it, a bit for each.</summary>
	public int Levels { get; set; } = AllLevels;

	/// <summary>The level it was simplified for, which is the only one that has it.</summary>
	public int? OnlyLevel { get; init; }

	/// <summary>What moves its morph targets, in the order it numbers them.</summary>
	public IEnumerable<string> Controls => Compiled.Morphs?.Data.GetArray( "m_FlexControllers" ).Select( x => x.GetString( "m_szName" ) ) ?? [];

	/// <summary>Whether a list of meshes in the document has it.</summary>
	public bool IsIn( ModelNode list ) => list.Data.GetArray( "meshes" ).Any( x => name.Equals( x.AsString(), StringComparison.OrdinalIgnoreCase ) );
}
