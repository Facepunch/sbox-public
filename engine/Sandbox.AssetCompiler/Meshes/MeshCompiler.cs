namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// Makes the render meshes of a model. One of these is for all of a model's meshes, which can be compiled side by side, as
/// it remembers the materials it has read.
/// </summary>
sealed class MeshCompiler( CompileContext context )
{
	readonly MeshMaterials materials = new( context );

	/// <summary>
	/// Compiles a mesh, reporting what's odd about it as warnings. What can't be compiled at all throws a
	/// <see cref="CompileException"/>.
	/// </summary>
	public CompiledMesh Compile( MeshDescription description )
	{
		void Warn( string message ) => context.Warning( message, description.Name );

		var meshes = VertexMeshBuilder.Build( description.Mesh, MeshSkeleton.SkinOf( description, Warn ), MeshSkeleton.PlaceOf( description ), Warn );
		var laidOut = new List<(VertexMesh Mesh, VertexSignature Signature)>();
		foreach ( var mesh in meshes )
		{
			mesh.SourceMaterial = mesh.Material;
			mesh.Material = materials.Resolve( mesh.Material, description.MaterialFolder, Warn );
			var (signature, isHidden) = materials.Find( mesh.Material, Warn );
			if ( !isHidden ) laidOut.Add( (mesh, signature) );
		}

		var kept = laidOut.ConvertAll( x => x.Mesh );
		if ( description.Curvature ) kept.ForEach( VertexCurvature.Add );
		var skeleton = MeshSkeleton.Create( description, kept );
		var full = description.FullTangents || description.HighPrecisionTexCoords;
		var buffers = MeshBuffers.Create( description, laidOut.ConvertAll( x => (x.Mesh, VertexLayout.Create( x.Mesh, x.Signature, full, Warn )) ), CompiledMorphs.HasAny( description ) );
		return new( description, skeleton, buffers ) { Morphs = CompiledMorphs.Create( description, kept, MorphTextureOf( description.Name ), Warn ) };
	}

	string MorphTextureOf( string mesh ) => $"{Path.ChangeExtension( context.ResourceName, null )}/{mesh.ToLowerInvariant()}_vmorf.vtex";
}
