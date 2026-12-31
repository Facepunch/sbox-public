using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Physics;

namespace Sandbox.AssetCompiler.Models;

/// <summary>What's in a model once the files its document names are read. Its modifiers change all of it together.</summary>
sealed class ModelContents( CompileContext context, ModelDocument document )
{
	public CompileContext Context => context;

	public ModelDocument Document => document;

	public ModelBones Bones { get; } = new();

	/// <summary>Everything that's drawn, by its node, in the order of the document.</summary>
	public OrderedDictionary<ModelNode, ModelMesh> Meshes { get; } = [];

	/// <summary>What's drawn of the pieces that the document has inside it. These aren't modified.</summary>
	public Dictionary<ModelNode, ModelMesh> PieceMeshes { get; } = [];

	/// <summary>What it collides with. It has the bones of before the modifiers, which it's given all of itself.</summary>
	public PhysicsDescription Physics { get; } = new();

	/// <summary>Takes a bone in the model's space of a file to where the modifiers put it, or null if they don't move any.</summary>
	public Func<Transform, Transform> Place { get; set; }

	/// <summary>What the bones of files are called now, where that isn't what the file calls them.</summary>
	public Dictionary<string, string> NewNames { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Reports what's wrong with a node, which fails the compile.</summary>
	public void Error( string message, ModelNode node ) => context.Error( message, node.ToString() );

	public void Warning( string message, ModelNode node ) => context.Warning( message, node.ToString() );
}
