using Sandbox.AssetCompiler.Animation;
using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Physics;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Compiles one model from its document.</summary>
sealed class ModelBuild( CompileContext context )
{
	const int IsModelDoc = 1 << 23;
	const int HasSkinnedMeshes = 1 << 10;

	readonly SortedSet<string> surfaceNames = new( StringComparer.OrdinalIgnoreCase );
	readonly List<string> surfaces = [];
	ModelContents model;

	public void Compile()
	{
		var text = context.ReadSourceText();
		var piece = ModelPiece.Of( context );
		model = new( context, piece is null ? ModelDocument.Load( context, text ) : ModelDocument.Create( context, piece.Root ) );
		var files = new ModelFiles( model );
		files.Load( piece );
		ModelPhysics.Read( model, files );
		ModelGestures.Open( model, files );
		var pieces = Modify( piece is not null );
		ModelAnimations.Prepare( model );
		ModelMaterials.ApplyDefaults( model );
		if ( context.Describing )
		{
			Describe();
			return;
		}
		if ( context.Failed ) return;

		var hitboxes = ModelParts.HitboxSets( model );
		foreach ( var hitbox in hitboxes.SelectMany( x => x.Hitboxes ) ) AddSurface( hitbox.Surface );
		var attachments = ModelParts.Attachments( model );
		var compiler = new ModelMeshCompiler( model );
		var meshes = compiler.Compile( attachments, hitboxes );
		var (animated, morphs) = Animated();
		var animation = ModelAnimationCompiler.Compile( context, ModelAnimations.Read( model, files, animated, morphs ) );
		var physics = PhysicsCompiler.Compile( model.Physics, context );
		if ( context.Failed ) return;
		foreach ( var surface in physics.Surfaces ) AddSurface( surface );
		foreach ( var other in pieces ) other.Compile( model );
		var physicsBlock = context.WriteBlock( "PHYS", physics.Data );

		var bodyGroups = new ModelBodyGroups( model, meshes );
		var levels = new ModelLevels( model );
		meshes.AddRange( compiler.Simplify( levels, meshes ) );
		levels.Assign( meshes );
		var materials = ModelMaterials.Groups( model, meshes.SelectMany( x => x.Compiled.Materials ) );
		var skeleton = Skeleton( animation is null ? null : animated, meshes, attachments, physics );
		if ( context.Failed ) return;

		// Says which block has what
		var control = new Kv3ObjectValue();
		if ( meshes.Count > 0 ) control.Add( "embedded_meshes", Kv3Format.List( meshes.Index(), x =>
		{
			x.Item.Blocks.Set( "mesh_index", x.Index );
			return x.Item.Blocks;
		} ) );
		control.Add( "embedded_physics", new Kv3ObjectValue() { { "phys_data_block", physicsBlock } } );
		if ( animation is not null ) control.Add( "embedded_animation", animation.Write( context ) );
		context.WriteBlock( "CTRL", control );
		context.WriteData( Data( meshes, bodyGroups, levels, materials, skeleton ) );
		SetEditData( meshes, bodyGroups, levels, materials, skeleton );
	}

	/// <summary>Applies the document's modifiers. Returns the pieces that it breaks into which it has inside it.</summary>
	List<ModelPiece> Modify( bool isPiece )
	{
		var pieces = ModelPiece.TakeAll( model );
		var areModified = ModelPiece.AreModified( model );
		if ( !areModified ) foreach ( var piece in pieces ) piece.Place( model, [] );
		ModelModifiers.Apply( model );
		if ( isPiece ) ModelPiece.Center( model );
		if ( areModified ) foreach ( var piece in pieces ) piece.Place( model, ModelModifiers.Of( model ) );
		return pieces;
	}

	/// <summary>Says which other assets' compiled files a compile would read.</summary>
	void Describe()
	{
		if ( BaseModelName.Length > 0 ) context.AddCompiledRead( BaseModelName );
		var materials = new MeshMaterials( context );
		foreach ( var (node, mesh) in model.Meshes ) Add( mesh, ModelMeshCompiler.MaterialFolderOf( node ) );
		foreach ( var mesh in model.PieceMeshes.Values )
		{
			ModelMaterials.ApplyDefaults( model, mesh );
			Add( mesh, "" );
		}

		void Add( ModelMesh mesh, string folder )
		{
			foreach ( var material in mesh.Mesh.Materials ) context.AddCompiledRead( materials.Resolve( material.ToString(), folder, x => { } ), orderOnly: true );
		}
	}

	void AddSurface( string name )
	{
		if ( !string.IsNullOrEmpty( name ) && surfaceNames.Add( name ) ) surfaces.Add( name );
	}

	string BaseModelName => model.Document.Root.Data.GetString( "base_model_name" );

	/// <summary>The bones and morph controls that animations are of. Only a model that has any needs those of the one it's based on.</summary>
	(AnimationSkeleton Bones, List<string> Morphs) Animated()
	{
		var morphs = ModelMorphs.Names( model );
		var isAnimated = model.Document.Singleton( "AnimationList" ).Below.Any( x => ModelAnimations.IsSequence( x.Kind ) );
		return isAnimated && BaseModelName.Length > 0 ? BaseModel.Read( context, BaseModelName, morphs ) : (OwnSkeleton(), morphs);
	}

	AnimationSkeleton OwnSkeleton()
	{
		var bones = ModelParts.UsedBones( model ).All.ToList();
		var numbers = bones.Index().ToDictionary( x => x.Item, x => x.Index );
		return new( [.. bones.Select( x => x.Name )], [.. bones.Select( x => x.Parent is null ? -1 : numbers[x.Parent] )], [.. bones.Select( x => new BoneTransform( x.Local.Position, x.Local.Rotation ) )] );
	}

	/// <param name="animated">What the model's animations are of, or null when it has none.</param>
	ModelSkeleton Skeleton( AnimationSkeleton animated, List<BuiltMesh> meshes, List<MeshAttachment> attachments, CompiledPhysics physics )
	{
		Transform PlaceOf( string name ) => model.Bones.Find( name )?.World ?? Transform.Zero;

		var skeleton = new ModelSkeleton();
		if ( animated is not null ) skeleton.Add( animated );
		foreach ( var mesh in meshes ) skeleton.Add( mesh.Compiled, mesh.Levels, PlaceOf );
		if ( meshes.Count > 0 )
		{
			skeleton.AddAttachments( attachments );
			skeleton.AddHitboxes( meshes.SelectMany( x => x.Compiled.HitboxBones ) );
		}

		foreach ( var (name, place) in physics.Bones ) skeleton.AddBody( name, model.Bones.Find( name )?.World ?? place );
		skeleton.Finish();
		return skeleton;
	}

	Kv3Value Data( List<BuiltMesh> meshes, ModelBodyGroups bodyGroups, ModelLevels levels, List<(string Name, string[] Materials)> materials, ModelSkeleton skeleton )
	{
		// Each mesh numbers bones and morph controls in its own way, and hitboxes have their bones after them
		var controls = meshes.SelectMany( x => x.Controls ).Distinct( StringComparer.OrdinalIgnoreCase ).Index().ToDictionary( x => x.Item, x => x.Index, StringComparer.OrdinalIgnoreCase );
		var numbers = new List<int>();
		var starts = new List<int>();
		foreach ( var mesh in meshes )
		{
			starts.Add( numbers.Count );
			numbers.AddRange( mesh.Compiled.Bones.Select( skeleton.Find ) );
			numbers.AddRange( mesh.Controls.Select( x => controls[x] ) );
			numbers.AddRange( mesh.Compiled.HitboxBones.Select( skeleton.Find ) );
		}

		return new Kv3ObjectValue()
		{
			{ "m_name", context.ResourceName },
			{ "m_modelInfo", Info( meshes.Any( x => x.Compiled.Bones.Count > 0 ) ) },
			{ "m_ExtParts", new Kv3ArrayValue( [] ) },
			{ "m_refMeshes", Kv3Format.List( meshes, x => Kv3NullValue.Instance ) },
			{ "m_refMeshGroupMasks", Kv3Format.List( meshes, x => (long)x.Choices ) },
			{ "m_refPhysGroupMasks", new Kv3ArrayValue( [] ) },
			{ "m_refLODGroupMasks", Kv3Format.List( meshes, x => x.Levels ) },
			{ "m_lodGroupSwitchDistances", Kv3Format.List( levels.Distances, x => x ) },
			{ "m_refPhysicsData", new Kv3ArrayValue( [] ) },
			{ "m_refPhysicsHitboxData", new Kv3ArrayValue( [] ) },
			{ "m_refAnimGroups", new Kv3ArrayValue( [] ) },
			{ "m_refSequenceGroups", new Kv3ArrayValue( [] ) },
			{ "m_meshGroups", Kv3Format.List( bodyGroups.Choices, x => x ) },
			{ "m_materialGroups", Kv3Format.List( materials, x => new Kv3ObjectValue() { { "m_name", x.Name }, { "m_materials", Kv3Format.List( x.Materials, Kv3Format.Resource ) } } ) },
			{ "m_nDefaultMeshGroupMask", (long)bodyGroups.Default },
			{ "m_modelSkeleton", skeleton.ToKv3() },
			{ "m_remappingTable", Kv3Format.List( numbers, x => (int)(ushort)x ) },
			{ "m_remappingTableStarts", Kv3Format.List( starts, x => (int)(ushort)x ) },
			{ "m_boneFlexDrivers", new Kv3ArrayValue( [] ) },
			{ "m_BodyGroupsHiddenInTools", Kv3Format.List( bodyGroups.Hidden, x => x ) },
		};
	}

	Kv3Value Info( bool isSkinned )
	{
		var (hull, view) = (Bounds( "Bounds Hull" ), Bounds( "Bounds View" ));
		return new Kv3ObjectValue()
		{
			{ "m_nFlags", IsModelDoc | (isSkinned ? HasSkinnedMeshes : 0) },
			{ "m_vHullMin", Kv3Format.Vector( hull.Mins ) },
			{ "m_vHullMax", Kv3Format.Vector( hull.Maxs ) },
			{ "m_vViewMin", Kv3Format.Vector( view.Mins ) },
			{ "m_vViewMax", Kv3Format.Vector( view.Maxs ) },
			{ "m_flMass", 0f },
			{ "m_vEyePosition", Kv3Format.Vector( Vector3.Zero ) },
			{ "m_flMaxEyeDeflection", 0f },
			{ "m_sSurfaceProperty", "" },
			{ "m_keyValueText", ModelKeyValues.Text( model ) },
		};
	}

	BBox Bounds( string kind )
	{
		var nodes = model.Document.In( "ModelDataList", kind ).ToArray();
		foreach ( var node in nodes.Skip( 1 ) ) model.Warning( "Only the first of these is used", node );
		return nodes.Length == 0 ? default : new( nodes[0].Data.GetVector3( "mins", new( -1, -1, 0 ) ), nodes[0].Data.GetVector3( "maxs", Vector3.One ) );
	}

	/// <summary>What tools show about a model without loading it.</summary>
	void SetEditData( List<BuiltMesh> meshes, ModelBodyGroups bodyGroups, ModelLevels levels, List<(string Name, string[] Materials)> materials, ModelSkeleton skeleton )
	{
		var closest = meshes.Where( x => (x.Levels & 1) != 0 ).ToArray();
		context.SetEditData( "model_is_modeldoc", 1 );
		context.SetEditData( "model_lod_count", levels.Distances.Length );
		context.SetEditData( "model_lod0_vertex_count", closest.Sum( x => x.Compiled.VertexCount ) );
		context.SetEditData( "model_total_vertex_count", meshes.Sum( x => x.Compiled.VertexCount ) );
		context.SetEditData( "model_lod0_triangle_count", closest.Sum( x => x.Compiled.TriangleCount ) );
		context.SetEditData( "model_total_triangle_count", meshes.Sum( x => x.Compiled.TriangleCount ) );
		context.SetEditData( "model_materialgroup_count", materials.Count );
		context.SetEditData( "model_bodygroup_count", bodyGroups.Count );
		context.SetEditData( "model_bone_count", skeleton.Count );
		context.SetEditData( "model_archetype_id", model.Document.Root.Data.GetString( "model_archetype" ) );
		context.SetEditData( "model_primary_associated_entity", model.Document.Root.Data.GetString( "primary_associated_entity" ) );
		foreach ( var (index, surface) in surfaces.Index() ) context.SetEditData( $"referenced_surface_property_{index}", surface );
	}
}
