using System;
using System.IO;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Create a vmdl file from a mesh. Will return non null if the asset was created successfully
	/// </summary>
	public static Asset CreateModelFromMeshFile( Asset meshFile, string targetAbsolutePath = null )
	{
		var modelFilename = targetAbsolutePath ?? System.IO.Path.ChangeExtension( meshFile.GetSourceFile( true ), ".vmdl" );

		if ( System.IO.File.Exists( modelFilename ) )
			return null;

		var document = ModelDocDocument.CreateEmpty();
		ModelDocEditorOperations.InitFromMesh( document, meshFile.Path, GetSourceMeshNames( meshFile.Path ) );
		return SaveNewModel( document, modelFilename );
	}

	/// <summary>Saves a document as a model asset and compiles it. Null if it can't be saved, which is logged.</summary>
	internal static Asset SaveNewModel( ModelDocDocument document, string path )
	{
		try
		{
			document.Save( path );
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Couldn't save {path}: {exception.Message}" );
			return null;
		}

		var asset = AssetSystem.RegisterFile( path );
		asset?.Compile( true );
		return asset;
	}

	/// <summary>
	/// Create a vmdl file from polygon meshes. Will return non null if the asset was created successfully
	/// </summary>
	public static Asset CreateModelFromPolygonMeshes( PolygonMesh[] polygonMeshes, string targetAbsolutePath )
	{
		if ( polygonMeshes is null || string.IsNullOrWhiteSpace( targetAbsolutePath ) )
			return null;

		var document = ModelDocDocument.CreateEmpty();
		var meshes = polygonMeshes.Where( x => x is not null && x.VertexHandles.Any() ).ToArray();
		if ( meshes.Length == 0 )
			return null;

		foreach ( var mesh in meshes ) AddMesh( document, mesh, Vector3.Zero, "All" );
		ModelDocImport.AddPhysicsMeshFromRender( document );
		return SaveNewModel( document, targetAbsolutePath );
	}

	static void AddMesh( ModelDocDocument document, PolygonMesh mesh, Vector3 origin, string physics ) =>
		ModelDocImport.AddMesh( document, PolygonMeshSource.ToSource( mesh, "", mesh.Transform, origin, x => x?.Name ?? "dev/helper/testgrid.vmat" ), physics );

	/// <summary>
	/// Create a vmdl file from mesh components. Will return non null if the asset was created successfully.
	/// The model's origin will be placed at the first mesh component's position.
	/// </summary>
	public static Asset CreateModelFromMeshComponents( MeshComponent[] meshComponents, string targetAbsolutePath )
	{
		if ( meshComponents is null || meshComponents.Length == 0 || string.IsNullOrWhiteSpace( targetAbsolutePath ) )
			return null;

		if ( !meshComponents[0].IsValid() )
			return null;

		var origin = meshComponents[0].WorldPosition;
		var meshes = meshComponents.Where( x => x.IsValid() && x.Mesh is { } mesh && mesh.VertexHandles.Any() ).ToArray();
		if ( meshes.Length == 0 )
			return null;

		var document = ModelDocDocument.CreateEmpty();
		foreach ( var component in meshes )
		{
			AddMesh( document, component.Mesh, origin, component.Collision switch
			{
				MeshComponent.CollisionType.None => "None",
				MeshComponent.CollisionType.Hull => "Hull",
				_ => "Mesh",
			} );
		}

		if ( meshes.Any( x => x.Collision is not (MeshComponent.CollisionType.None or MeshComponent.CollisionType.Hull) ) ) ModelDocImport.AddPhysicsMeshFromRender( document );
		if ( meshes.Any( x => x.Collision == MeshComponent.CollisionType.Hull ) ) ModelDocImport.AddPhysicsHullFromRender( document );
		return SaveNewModel( document, targetAbsolutePath );
	}
}
