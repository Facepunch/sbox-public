using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Physics;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>
/// A render mesh of a model while the nodes of its document are applied to it, one after another: what one of them loaded
/// or made, in the model's space and in inches.
/// </summary>
sealed class ModelMesh
{
	/// <summary>Its polygons. The joints of its skin are indices of <see cref="Bones"/>.</summary>
	public SourceMesh Mesh { get; }

	/// <summary>The bones that came with it, parents before their children.</summary>
	public List<MeshBone> Bones { get; private set; } = [];

	/// <summary>
	/// The bone of the model that all of it is relative to and moves with, or null. It has no skin then.
	/// </summary>
	public string ParentBone { get; private set; }

	/// <summary>The attachment points that came with it. Renaming bones is all that changes them, since the model has its own from then on.</summary>
	public List<SourceAttachment> Attachments { get; } = [];

	public List<SourceMorphControl> MorphControls { get; } = [];

	/// <summary>How the controls move each morph target. When there are controls, every target has one.</summary>
	public List<SourceMorphRule> MorphRules { get; } = [];

	/// <summary>
	/// How far each morph target stretches (above 0) or squeezes the surface at the vertices where it does, for materials
	/// with wrinkles. Those it was never worked out for aren't here.
	/// </summary>
	public Dictionary<string, (int[] Vertices, float[] Values)> Wrinkles { get; private init; } = new( StringComparer.OrdinalIgnoreCase );

	internal ModelMesh( SourceMesh mesh, IEnumerable<MeshBone> bones = null, string parentBone = null )
	{
		Mesh = mesh;
		if ( bones is not null ) Bones.AddRange( bones );
		if ( !string.IsNullOrEmpty( parentBone ) ) (ParentBone, mesh.Skin) = (parentBone, null);
	}

	/// <summary>Brings in what a RenderMeshFile uses of its file. Its modifiers are for <see cref="Modify"/>.</summary>
	/// <param name="material">The .vmat each material is.</param>
	public static ModelMesh Import( SourceScene scene, Kv3Value node, Func<SourceMaterial, string> material, Action<string> warn )
	{
		var meshes = Choose( scene, node.Get( "import_filter" ), warn );
		foreach ( var part in meshes.Where( x => x.Skin is { Joints.Length: > 0 } ) )
		{
			var loose = Enumerable.Range( 0, part.Positions.Length ).Count( part.Skin.IsLoose );
			if ( loose > 0 ) warn( $"{loose} of the {part.Positions.Length} vertices of \"{part.Name}\" have no weights, so they move with \"{scene.Nodes[part.Skin.Joints[0]].Name}\"" );
		}
		var placement = new MeshPlacement
		{
			Scale = node.GetFloat( "import_scale", 1 ),
			Rotation = node.GetAngles( "import_rotation" ).ToRotation(),
			Offset = node.GetVector3( "import_translation" ) - Origin( scene, meshes, node ),
		};
		var mesh = MeshMerge.Merge( scene, meshes, placement, material );
		var bones = MeshBones.Of( scene, out var numbers );
		for ( var i = 0; i < bones.Count; i++ ) bones[i] = bones[i] with { Bind = Place( bones[i].Bind, placement ) };
		mesh.Skin = MeshBones.Renumber( mesh.Skin, numbers, bones.Count );

		var model = new ModelMesh( mesh, bones, node.GetString( "parent_bone" ) );
		model.Attachments.AddRange( scene.Attachments.Select( x => x with { Local = x.Local with { Position = x.Local.Position * placement.Scale } } ) );
		model.AddMorphs( scene );
		return model;
	}

	/// <summary>The bones of a SkeletonFile.</summary>
	/// <param name="modifiers">The mesh modifiers it has, in the document's order.</param>
	public static List<MeshBone> ImportBones( SourceScene scene, Kv3Value node, IEnumerable<(string Kind, Kv3Value Node)> modifiers, Action<string> warn )
	{
		var placement = new MeshPlacement { Scale = node.GetFloat( "import_scale", 1 ) };
		var model = new ModelMesh( new() { Name = "" }, MeshBones.Of( scene, out _ ).Select( x => x with { Bind = Place( x.Bind, placement ) } ) );
		foreach ( var (kind, modifier) in modifiers ) model.Modify( kind, modifier, warn );
		return model.Bones;
	}

	/// <summary>Makes what a RenderPrimitiveBox, Plane, Sphere or Mesh describes.</summary>
	public static ModelMesh CreatePrimitive( string kind, Kv3Value node ) => PrimitiveMeshes.Create( kind, node );

	/// <summary>Makes one mesh of several, each somewhere in the model. It's all one thing that nothing moves or morphs.</summary>
	public static ModelMesh Join( IReadOnlyList<(ModelMesh Mesh, Transform Place)> meshes )
	{
		var scene = new SourceScene();
		var parts = new List<SourceMesh>();
		foreach ( var (mesh, place) in meshes )
		{
			var from = mesh.Mesh;
			var part = new SourceMesh { Name = from.Name, Node = scene.Nodes.Count, Positions = from.Positions, Corners = from.Corners, FaceSizes = from.FaceSizes, FaceMaterials = from.FaceMaterials };
			part.Materials.AddRange( from.Materials );
			part.Streams.AddRange( from.Streams );
			parts.Add( part );
			scene.Nodes.Add( new() { Local = place } );
		}
		return new( MeshMerge.Merge( scene, parts, new(), x => x.ToString() ) );
	}

	/// <summary>Applies a modifier that's under the node this is from. The order they're applied in is the document's.</summary>
	public void Modify( string kind, Kv3Value node, Action<string> warn ) => MeshModifiers.Apply( this, kind, node, warn );

	/// <summary>Makes it bigger or smaller, or its own mirror image, with its bones.</summary>
	public void Resize( in ScaleAndMirror by )
	{
		var (x, y, z) = (by.MirrorX ? -1 : 1, by.MirrorY ? -1 : 1, by.MirrorZ ? -1 : 1);

		// A bone can't be inside out, so once it's mirrored it's what is left and right of it that swap, whichever way that was
		if ( ParentBone is not null ) (x, y, z) = by.FlipBones ? (-1, x * y * z, -1) : (1, x * y * z, 1);
		MeshMerge.Resize( Mesh, new Vector3( x, y, z ) * by.Scale );
		for ( var i = 0; i < Bones.Count; i++ ) Bones[i] = Bones[i] with { Bind = by.Bone( Bones[i].Bind ) };
	}

	/// <summary>Moves it, with its bones. One that's on a bone is where that is.</summary>
	public void Translate( Vector3 by )
	{
		if ( ParentBone is null )
		{
			foreach ( ref var position in Mesh.Positions.AsSpan() ) position += by;
		}
		for ( var i = 0; i < Bones.Count; i++ ) Bones[i] = Bones[i] with { Bind = Bones[i].Bind with { Position = Bones[i].Bind.Position + by } };
	}

	/// <param name="name">What a bone is called instead.</param>
	public void RenameBones( Func<string, string> name )
	{
		RenameOwnBones( name );
		if ( ParentBone is not null ) ParentBone = name( ParentBone );
	}

	/// <summary>Renames the bones that came with it, but not the one of the model that it's on.</summary>
	internal void RenameOwnBones( Func<string, string> name )
	{
		for ( var i = 0; i < Bones.Count; i++ ) Bones[i] = Bones[i] with { Name = name( Bones[i].Name ) };
		for ( var i = 0; i < Attachments.Count; i++ ) Attachments[i] = Attachments[i] with { Joint = name( Attachments[i].Joint ) };
	}

	public void RemoveMorphs()
	{
		Mesh.Shapes.Clear();
		MorphControls.Clear();
		MorphRules.Clear();
		Wrinkles.Clear();
	}

	/// <summary>Skins it as another mesh is: each vertex like whichever of the other's is nearest.</summary>
	public void CopySkin( ModelMesh from ) => SkinTransfer.Copy( from, this );

	/// <summary>Makes a copy with fewer triangles, for one of the model's levels of detail.</summary>
	/// <param name="error">How far its surface is from this one's, in parts of the mesh's size.</param>
	public ModelMesh Simplify( LodSimplification options, out float error, Action<string> warn = null ) => MeshSimplifier.Simplify( this, options, warn ?? (x => { }), out error );

	/// <summary>Something with the same bones and morph targets, but other polygons.</summary>
	internal ModelMesh With( SourceMesh mesh )
	{
		var model = new ModelMesh( mesh, Bones, ParentBone ) { Wrinkles = new( Wrinkles, Wrinkles.Comparer ) };
		model.Attachments.AddRange( Attachments );
		model.MorphControls.AddRange( MorphControls );
		model.MorphRules.AddRange( MorphRules );
		return model;
	}

	/// <summary>Leaves out bones. What they moved goes with another.</summary>
	/// <param name="target">The bone that moves what those that go did, which has to stay.</param>
	internal void RemoveBones( Predicate<int> goes, int target )
	{
		var numbers = new int[Bones.Count];
		var kept = new List<MeshBone>();
		for ( var i = 0; i < numbers.Length; i++ )
		{
			numbers[i] = -1;
			if ( goes( i ) ) continue;
			var parent = Bones[i].Parent;
			while ( parent >= 0 && numbers[parent] < 0 ) parent = Bones[parent].Parent;
			numbers[i] = kept.Count;
			kept.Add( Bones[i] with { Parent = parent < 0 ? -1 : numbers[parent] } );
		}
		for ( var i = 0; i < numbers.Length; i++ )
		{
			if ( numbers[i] < 0 ) numbers[i] = numbers[target];
		}
		Mesh.Skin = MeshBones.Renumber( Mesh.Skin, numbers, kept.Count );
		Bones = kept;
	}

	/// <summary>Leaves it without bones, so nothing moves it.</summary>
	internal void RemoveSkeleton()
	{
		Bones.Clear();
		Mesh.Skin = null;
	}

	internal void SetSkin( SourceSkin skin, IEnumerable<MeshBone> bones )
	{
		(Mesh.Skin, Bones) = (skin, [.. bones]);
	}

	/// <summary>The meshes of a file that a node's import filter lets in.</summary>
	internal static List<SourceMesh> Choose( SourceScene scene, Kv3Value filter, Action<string> warn )
	{
		var exceptions = filter.GetArray( "exception_list" ).Select( x => x.AsString() ).ToArray();
		var meshes = new ImportFilter( filter.GetBool( "exclude_by_default" ), exceptions ).Choose( scene );
		if ( meshes.Count == 0 ) warn( scene.Meshes.Count == 0 ? "The file has no meshes" : "The import filter leaves out every mesh of the file" );
		foreach ( var name in exceptions.Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			var count = scene.Meshes.Count( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) );
			if ( count > 1 ) warn( $"The import filter goes for all {count} meshes that the file has called \"{name}\"" );
		}
		return meshes;
	}

	/// <summary>The point of the meshes that's to be where the file's origin is.</summary>
	static Vector3 Origin( SourceScene scene, List<SourceMesh> meshes, Kv3Value node )
	{
		var (x, y, z) = (node.GetString( "align_origin_x_type" ), node.GetString( "align_origin_y_type" ), node.GetString( "align_origin_z_type" ));
		if ( !IsAligned( x ) && !IsAligned( y ) && !IsAligned( z ) ) return default;

		var (min, max) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ));
		foreach ( var mesh in meshes )
		{
			var world = scene.WorldOf( mesh.Node );
			foreach ( var position in mesh.Positions )
			{
				var placed = world.PointToWorld( position );
				(min, max) = (Vector3.Min( min, placed ), Vector3.Max( max, placed ));
			}
		}
		return min.x > max.x ? default : new( Side( x, min.x, max.x ), Side( y, min.y, max.y ), Side( z, min.z, max.z ) );

		static bool IsAligned( string side ) => side is "BoundsMin" or "BoundsCenter" or "BoundsMax";

		static float Side( string side, float min, float max ) => side switch
		{
			"BoundsMin" => min,
			"BoundsCenter" => (min + max) * 0.5f,
			"BoundsMax" => max,
			_ => 0,
		};
	}

	/// <summary>Where a bone is once the mesh that's bound to it is where a placement puts it.</summary>
	static Transform Place( in Transform bone, in MeshPlacement placement ) =>
		new( (placement.Rotation * bone.Position + placement.Offset) * placement.Scale, placement.Rotation * bone.Rotation );

	void AddMorphs( SourceScene scene )
	{
		MorphControls.AddRange( scene.MorphControls );
		MorphRules.AddRange( scene.MorphRules );
		if ( MorphControls.Count == 0 && MorphRules.Count == 0 ) return;

		var ruled = MorphRules.Select( x => x.Target ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var controls = MorphControls.Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var target in scene.Meshes.SelectMany( x => x.Shapes ).Select( x => x.Name ) )
		{
			if ( !ruled.Add( target ) ) continue;
			MorphRules.Add( new( target, target ) );
			if ( controls.Add( target ) ) MorphControls.Add( new( target ) );
		}
	}
}
