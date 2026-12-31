using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Textures;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Compiles what a model draws into blocks of its file.</summary>
sealed class ModelMeshCompiler
{
	const string UnnamedMesh = "unnamed_";

	readonly ModelContents model;
	readonly CompileContext context;
	readonly MeshCompiler compiler;
	readonly List<MeshBone> bones = [];

	public ModelMeshCompiler( ModelContents model )
	{
		(this.model, context, compiler) = (model, model.Context, new( model.Context ));

		var numbers = new Dictionary<ModelBone, int>();
		foreach ( var bone in model.Bones.All )
		{
			numbers.Add( bone, bones.Count );
			var parent = bone.Parent is null ? -1 : numbers[bone.Parent];
			bones.Add( new( bone.Name, parent, parent < 0 ? bone.Local : bones[parent].Bind.ToWorld( bone.Local ) ) );
		}
	}

	static Kv3Value Markup( ModelNode mesh ) => mesh.Below.FirstOrDefault( x => x.Is( "RenderMeshMarkup" ) )?.Data;

	/// <summary>Where a mesh's materials are when they aren't where their names say.</summary>
	public static string MaterialFolderOf( ModelNode mesh ) => Markup( mesh ).GetString( "material_search_path" );

	/// <summary>Compiles every mesh of the document.</summary>
	public List<BuiltMesh> Compile( List<MeshAttachment> attachments, List<MeshHitboxSet> hitboxes )
	{
		var kept = ModelParts.KeptBones( model );
		var (controls, rules) = (ModelMorphs.Controls( model ), ModelMorphs.Rules( model ));
		var unnamed = 0;
		var descriptions = new List<(BuiltMesh Mesh, MeshDescription Description)>();
		foreach ( var (node, mesh) in model.Meshes )
		{
			var name = node.Name.Length > 0 ? node.Name : $"{UnnamedMesh}{++unnamed}";
			if ( name.Contains( '@' ) ) model.Error( "A mesh can't have an @ in its name", node );
			var markup = Markup( node );
			descriptions.Add( (new( node, name, mesh ), new()
			{
				Name = name.ToLowerInvariant(),
				Mesh = mesh.Mesh,
				Joints = [.. mesh.Bones.Select( x => x.Name )],
				ParentBone = mesh.ParentBone,
				Bones = bones,
				KeepBones = kept,
				Attachments = attachments,
				HitboxSets = hitboxes,
				InsideOut = MeshSortOptions.Read( node.Below.FirstOrDefault( x => x.Is( "MeshSortOptions" ) )?.Data ),
				FullTangents = markup.GetBool( "use_expensive_tangents" ),
				HighPrecisionTexCoords = markup.GetBool( "high_high_precision_texcoords" ),
				Curvature = markup.GetBool( "calc_per_vertex_curvature" ),
				PreferDenseTexCoords = markup.GetBool( "prefer_high_density_tris_in_uv_density_calc" ),
				MaterialFolder = MaterialFolderOf( node ),
				MorphControls = controls,
				MorphRules = rules,
				Wrinkles = mesh.Wrinkles,
				Morphs = ModelMorphs.Options( node ),
			}) );
		}
		return Compile( descriptions );
	}

	/// <summary>
	/// Makes and compiles the meshes of the levels of detail that are simplified automatically. They have no attachments or
	/// hitboxes, which are asked for of the closest level.
	/// </summary>
	public List<BuiltMesh> Simplify( ModelLevels levels, IReadOnlyList<BuiltMesh> meshes )
	{
		var made = levels.Simplify( meshes, context.Token );
		return Compile( [.. made.Select( x =>
		{
			var source = meshes[x.Source];
			var name = AutoLods.NameOf( source.Name, x.Level );
			return (new BuiltMesh( source.Node, name, x.Mesh ) { OnlyLevel = x.Level, Choices = source.Choices }, new MeshDescription
			{
				Name = name.ToLowerInvariant(),
				Mesh = x.Mesh.Mesh,
				Joints = [.. x.Mesh.Bones.Select( bone => bone.Name )],
				ParentBone = x.Mesh.ParentBone,
				Bones = bones,
				MaterialFolder = MaterialFolderOf( source.Node ),
			});
		} )] );
	}

	List<BuiltMesh> Compile( List<(BuiltMesh Mesh, MeshDescription Description)> meshes )
	{
		Parallel.ForEach( meshes, new ParallelOptions { CancellationToken = context.Token }, each =>
		{
			try
			{
				each.Mesh.Compiled = compiler.Compile( each.Description );
			}
			catch ( CompileException exception )
			{
				model.Error( exception.Message, each.Mesh.Node );
			}
		} );

		var compiled = meshes.Select( x => x.Mesh ).Where( x => x.Compiled is not null ).ToList();
		foreach ( var mesh in compiled ) Write( mesh );
		return compiled;
	}

	void Write( BuiltMesh mesh )
	{
		var (compiled, morphs) = (mesh.Compiled, mesh.Compiled.Morphs);
		mesh.Blocks = new Kv3ObjectValue()
		{
			{ "name", mesh.Name.ToLowerInvariant() },
			{ "data_block", context.WriteBlock( "MDAT", compiled.Data ) },
			{ "vbib_block", context.WriteBlock( "MBUF", compiled.Buffers ) },
			{ "morph_block", morphs is null ? -1 : context.WriteBlock( "MRPH", morphs.Data ) },
			{ "meshlet_block", -1 },
			{ "morph_texture", Kv3Format.Resource( morphs?.TexturePath ?? "" ) },
		};
		if ( morphs is not null ) Image.CompileChild( context, morphs.TexturePath, TextureOf( morphs ), "RGBA8888" );
	}

	static FloatImage TextureOf( CompiledMorphs morphs )
	{
		var image = new FloatImage( morphs.TextureSize, morphs.TextureSize );
		for ( var channel = 0; channel < 4; channel++ )
		{
			var values = image[channel];
			for ( var i = 0; i < values.Length; i++ ) values[i] = morphs.Texels[i * 4 + channel] / 255f;
		}
		return image;
	}
}
