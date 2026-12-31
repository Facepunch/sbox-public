using System.Runtime.InteropServices;
using System.Text;
using Sandbox.AssetCompiler.ModelMeshes;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// A piece that a model breaks into which is in the model's own document. It's compiled to a model of its own, in a folder
/// that's called what the model is.
/// </summary>
sealed class ModelPiece
{
	const string Argument = "piece";
	const string Drawn = "RenderMesh";
	const string DefaultName = "piece";
	const string PropData = "prop_data";

	static readonly Kv3Header header = new( "text", "e21c7f3c-8a33-41c5-9977-a76d3a32aa0d", "modeldoc", "141d1e66-eebf-4440-be28-a74cd93426eb" );

	readonly ModelNode node;
	string path;

	/// <summary>Its document. Everything in it is where it is in the model until <see cref="Center"/>.</summary>
	public ModelNode Root { get; } = new( "RootNode", "", new Kv3ObjectValue() );

	/// <summary>The meshes that nodes of its document have already.</summary>
	public Dictionary<ModelNode, ModelMesh> Meshes { get; } = [];

	ModelPiece( ModelNode node ) => this.node = node;

	/// <summary>The piece a compile is of, or null when it's of a document.</summary>
	public static ModelPiece Of( CompileContext context ) => context.Argument<ModelPiece>( Argument );

	/// <summary>
	/// Takes the pieces out of a document, leaving the nodes that say how they break off. What's changed in the model
	/// after this isn't in them.
	/// </summary>
	public static List<ModelPiece> TakeAll( ModelContents model )
	{
		var pieces = new List<ModelPiece>();
		foreach ( var node in model.Document.In( "BreakPieceList", "BreakPieceEmbedded" ).Where( x => x.Above( "BreakPieceEmbedded" ) is null ).ToArray() )
		{
			var piece = new ModelPiece( node );
			if ( piece.Take( model ) ) pieces.Add( piece );
		}
		return pieces;
	}

	bool Take( ModelContents model )
	{
		var inside = node.InFolders.ToArray();
		var drawn = inside.Where( ModelFiles.IsDrawn ).OrderBy( x => x.Kind != "RenderMeshFile" ).ToArray();
		if ( drawn.Length == 0 )
		{
			model.Error( "It has no meshes", node );
			return false;
		}

		// One that couldn't be read is an error already
		var meshes = drawn.Select( x => model.PieceMeshes.GetValueOrDefault( x ) ).Where( x => x is not null )
			.Select( x => (x, model.Bones.Find( x.ParentBone )?.World ?? Transform.Zero) ).ToArray();
		if ( meshes.Length < drawn.Length ) return false;

		// Its lists are in the order they're used in
		List( "ModelModifierList" );
		foreach ( var child in inside.Except( drawn ) )
		{
			foreach ( var below in child.Below.Where( model.PieceMeshes.ContainsKey ) ) Meshes.Add( below, model.PieceMeshes[below] );
			List( child.List ).Add( child );
		}

		var mesh = new ModelNode( Drawn, "", new Kv3ObjectValue() );
		List( "RenderMeshList" ).Add( mesh );
		Meshes.Add( mesh, ModelMesh.Join( meshes ) );

		var surface = node.Data.GetString( "surface_prop_override" );
		var shapes = List( "PhysicsShapeList" ).Children;
		if ( surface.Length > 0 ) foreach ( var shape in shapes ) shape.Set( "surface_prop", surface );
		if ( !node.Data.GetBool( "manual_mode" ) ) AddMissing( model, surface );
		return true;
	}

	/// <summary>Adds what nearly every piece needs, where the document doesn't.</summary>
	void AddMissing( ModelContents model, string surface )
	{
		foreach ( var group in model.Document.Singleton( "MaterialGroupList" ).InFolders.Where( x => x.Is( "BaseMaterialRemap" ) ) ) List( "MaterialGroupList" ).Add( group.Copy() );

		if ( List( "PhysicsShapeList" ).Children.Count == 0 )
		{
			if ( surface.Length == 0 ) surface = model.Document.In( "PhysicsShapeList", "BasePhysicsShape" ).FirstOrDefault()?.Data.GetString( "surface_prop" ) ?? "default";
			List( "PhysicsShapeList" ).Add( new( "PhysicsHullFromRender", "", new Kv3ObjectValue() { { "surface_prop", surface } } ) );
		}

		var isProp = List( "GameDataList" ).Children.Any( x => x.Is( "GenericGameData" ) && x.Data.GetString( "game_class" ).Equals( PropData, StringComparison.OrdinalIgnoreCase ) );
		if ( isProp ) return;
		var keys = new Kv3ObjectValue();
		if ( Root.Children.SelectMany( x => x.Children ).Any( x => x.Is( "BreakPiece" ) || x.Is( "BreakCommand" ) ) ) keys.Add( "health", "5" );
		List( "GameDataList" ).Add( new( "GenericGameData", "", new Kv3ObjectValue() { { "game_class", PropData }, { "game_keys", keys } } ) );
	}

	ModelNode List( string kind )
	{
		if ( Root.Children.Find( x => x.Kind == kind ) is { } list ) return list;
		Root.Add( list = new( kind, "", new Kv3ObjectValue() ) );
		return list;
	}

	/// <summary>Whether what a document's modifiers do is done to its pieces. It isn't to those that are before them in the document.</summary>
	public static bool AreModified( ModelContents model )
	{
		var lists = model.Document.Root.Children;
		return lists.FindIndex( x => x.Kind == "BreakPieceList" ) > lists.FindIndex( x => x.Kind == "ModelModifierList" );
	}

	/// <summary>Has the model break into the model this will be.</summary>
	/// <param name="modifiers">What the model was modified by, for this to be too.</param>
	public void Place( ModelContents model, IEnumerable<ModelNode> modifiers )
	{
		foreach ( var modifier in modifiers.Where( x => x.Kind is "ModelModifier_ScaleAndMirror" or "ModelModifier_Translate" ) ) List( "ModelModifierList" ).Add( modifier.Copy() );

		// The piece has its name already, so this gets another number
		var child = new ModelNode( "ChildDocument", node.Name.Length > 0 ? node.Name : DefaultName, new Kv3ObjectValue() );
		model.Document.AddRenamed( "ChildDocumentList", child );
		path = $"{Path.ChangeExtension( model.Context.ResourceName, null )}/{child.Name}.vmdl";
		if ( path.Contains( '@' ) ) model.Error( "A piece can't have an @ in its name", node );

		var other = new ModelNode( "BreakPieceExternal", node.Name, node.Data.Clone() );
		other.Set( "model", path );
		model.Document.Replace( node, [other] );
	}

	/// <summary>Compiles it as part of the model.</summary>
	public void Compile( ModelContents model )
	{
		var data = Encoding.UTF8.GetBytes( Kv3TextSerializer.Write( new( header, new Kv3ObjectValue() { { "rootNode", Root.ToKv3() } } ) ) );
		var fingerprint = Meshes.Values.Aggregate( CompileSession.Checksum( data ), ( x, mesh ) => x * 31 + CompileSession.Checksum( MemoryMarshal.AsBytes( mesh.Mesh.Positions.AsSpan() ).ToArray() ) );
		if ( model.Context.CompileChild( path, data, (Argument, this, fingerprint) ) is null ) model.Error( "It can't be compiled", node );
	}

	/// <summary>
	/// Moves the model of a piece to the origin, with an attachment where the origin of what it breaks off is: that's how the
	/// game puts it in the right place.
	/// </summary>
	public static void Center( ModelContents model )
	{
		model.Document.Add( "AttachmentList", new( "Attachment", "placementOrigin", new Kv3ObjectValue() ) );
		var positions = model.Meshes.Values.SelectMany( x => x.Mesh.Positions ).ToArray();
		if ( positions.Length == 0 ) return;

		// It's one of the modifiers, for the pieces this breaks into to be moved with it
		var move = new ModelNode( "ModelModifier_Translate", "", new Kv3ObjectValue() );
		move.Set( "translation", -BBox.FromPoints( positions ).Center );
		model.Document.Add( "ModelModifierList", move );
		ModelModifiers.Apply( model, move );
	}
}
