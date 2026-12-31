using System.Collections.Concurrent;
using Sandbox.AssetCompiler.Animation;
using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Sources;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// The model files a document's meshes and physics are from, each read once. <see cref="Load"/> puts what's in them in the
/// model: meshes, bones, attachments and morphs.
/// </summary>
sealed class ModelFiles( ModelContents model )
{
	readonly ConcurrentDictionary<string, Lazy<SourceScene>> scenes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Reads the file a node names, or throws <see cref="CompileException"/>.</summary>
	public SourceScene Read( ModelNode node ) => Read( node.Data.GetString( "filename" ) );

	public SourceScene Read( string path ) => scenes.GetOrAdd( Checked( path ), x => new( () => SourceFile.Load( model.Context, x ) ) ).Value;

	/// <summary>Reads a file for its animation, with its bones called what the model calls them. It isn't kept, as there can be many.</summary>
	public SourceScene ReadAnimation( string path )
	{
		path = Checked( path );
		var scene = scenes.TryGetValue( path, out var read ) ? read.Value : SourceFile.Load( model.Context, path );
		if ( model.NewNames.Count == 0 ) return scene;

		var renamed = new SourceScene();
		foreach ( var node in scene.Nodes )
		{
			renamed.Nodes.Add( new() { Name = model.NewNames.GetValueOrDefault( AnimationSkeleton.CleanName( node.Name ), node.Name ), Parent = node.Parent, Local = node.Local, IsJoint = node.IsJoint, IsBone = node.IsBone } );
		}
		renamed.Animations.AddRange( scene.Animations );
		return renamed;
	}

	static string Checked( string path )
	{
		path = path.Replace( '\\', '/' );
		if ( path.Length == 0 ) throw new CompileException( "It has no file" );
		if ( Path.IsPathRooted( path ) ) throw new CompileException( $"{path} is a full path. Files have to be in the project" );
		return path;
	}

	/// <summary>Makes something of every node, at once. Those that can't be are reported and left out.</summary>
	public (ModelNode Node, T Made)[] Make<T>( IEnumerable<ModelNode> nodes, Func<ModelNode, T> make )
	{
		var made = nodes.Select( x => (Node: x, Made: default( T )) ).ToArray();
		Parallel.For( 0, made.Length, new ParallelOptions { CancellationToken = model.Context.Token }, i =>
		{
			try
			{
				made[i].Made = make( made[i].Node );
			}
			catch ( CompileException exception )
			{
				model.Error( exception.Message, made[i].Node );
			}
		} );
		return [.. made.Where( x => x.Made is not null )];
	}

	/// <summary>Whether a node is something that's drawn, from a file or not.</summary>
	public static bool IsDrawn( ModelNode node ) => node.Is( "RenderMeshFile" ) || node.Is( "Primitive" ) || node.Is( "RenderPrimitiveMesh" );

	/// <summary>Loads the meshes and the skeleton. The document's own bones come first.</summary>
	/// <param name="piece">What the document is from, if it's a piece of another model.</param>
	public void Load( ModelPiece piece = null )
	{
		var document = model.Document;
		model.Bones.Read( document );

		var modifiers = document.LoadOrder.ToDictionary( x => x.Node, x => x.Modifiers );
		var meshes = new Dictionary<ModelNode, ModelMesh>( piece?.Meshes ?? [] );
		var files = Make<object>( document.LoadOrder.Select( x => x.Node ).Where( x => !meshes.ContainsKey( x ) && (x.Is( "RenderMeshFile" ) || x.Is( "SkeletonFile" )) ), node =>
		{
			void Warn( string message ) => model.Warning( message, node );
			var scene = Read( node );
			if ( node.Is( "SkeletonFile" ) ) return ModelMesh.ImportBones( scene, node.Data, modifiers[node].Select( x => (x.Kind, x.Data) ), Warn );

			var mesh = ModelMesh.Import( scene, node.Data, Material, Warn );
			foreach ( var modifier in modifiers[node] ) mesh.Modify( modifier.Kind, modifier.Data, x => model.Warning( x, modifier ) );
			return mesh;
		} );

		foreach ( var (node, made) in files )
		{
			if ( made is List<MeshBone> bones )
			{
				Add( bones, true );
				continue;
			}
			var mesh = meshes[node] = (ModelMesh)made;
			Add( mesh.Bones, false );
			foreach ( var attachment in mesh.Attachments ) Add( attachment );
			AddMorphs( node, mesh );
		}

		foreach ( var (list, drawn) in ((string, IDictionary<ModelNode, ModelMesh>)[])[("RenderMeshList", model.Meshes), ("BreakPieceList", model.PieceMeshes)] )
		{
			foreach ( var node in document.Singleton( list ).Below )
			{
				if ( meshes.TryGetValue( node, out var mesh ) ) drawn.Add( node, mesh );
				else if ( IsDrawn( node ) && !node.Is( "RenderMeshFile" ) ) drawn.Add( node, ModelMesh.CreatePrimitive( node.Kind, node.Data ) );
			}
		}
	}

	string Material( SourceMaterial material ) => FixedMaterial( material.Resolve( x => model.Context.Resolve( x ) is not null ) );

	/// <summary>A material's name as compiled files have it, or as it is if it can't be one.</summary>
	public static string FixedMaterial( string name )
	{
		try
		{
			return ResourceNames.Fix( name, "vmat" );
		}
		catch ( ArgumentException )
		{
			return name;
		}
	}

	/// <summary>Adds the bones of a file that the skeleton doesn't have.</summary>
	void Add( List<MeshBone> bones, bool keep )
	{
		foreach ( var bone in bones )
		{
			var parent = bone.Parent < 0 ? null : bones[bone.Parent];
			var added = model.Bones.Add( bone.Name, parent?.Name, parent is null ? bone.Bind : parent.Bind.ToLocal( bone.Bind ) );
			if ( added is not null ) added.IsKept = keep;
		}
	}

	void Add( SourceAttachment attachment )
	{
		var node = new ModelNode( "Attachment", attachment.Name, new Kv3ObjectValue() );
		node.Set( "parent_bone", attachment.Joint ?? "" );
		node.Set( "relative_origin", attachment.Local.Position );
		node.Set( "relative_angles", attachment.Local.Rotation.Angles() );
		model.Document.Add( "AttachmentList", node );
	}

	/// <summary>Adds the morph controls and rules of a mesh to the model's. Its rules win over others for the same target.</summary>
	void AddMorphs( ModelNode from, ModelMesh mesh )
	{
		foreach ( var control in mesh.MorphControls )
		{
			var node = new ModelNode( "MorphControl", control.Name, new Kv3ObjectValue() { { "stereo", control.Stereo } } );
			node.Set( "min_value", control.Min );
			node.Set( "max_value", control.Max );
			model.Document.Add( "MorphControlList", node );
		}

		var rules = new Dictionary<string, ModelNode>( StringComparer.OrdinalIgnoreCase );
		if ( mesh.MorphRules.Count > 0 ) foreach ( var node in model.Document.In( "MorphRuleList", "MorphRule" ) ) rules.TryAdd( node.Data.GetString( "target" ), node );
		foreach ( var (target, expression) in mesh.MorphRules )
		{
			if ( !rules.TryGetValue( target, out var node ) )
			{
				rules[target] = node = new( "MorphRule", "", new Kv3ObjectValue() { { "target", target } } );
				model.Document.Add( "MorphRuleList", node );
			}
			else if ( node.Data.GetString( "expression" ) is var old && !old.Equals( expression, StringComparison.OrdinalIgnoreCase ) )
			{
				model.Warning( $"Its morph rule \"{target} = {expression}\" replaces \"{target} = {old}\"", from );
			}
			node.Set( "expression", expression );
		}
	}
}
