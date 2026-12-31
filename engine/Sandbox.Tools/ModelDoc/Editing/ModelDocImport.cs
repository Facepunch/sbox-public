using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Models;
using Sandbox.AssetCompiler.ModelTools;
using Sandbox.AssetCompiler.Sources;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Editing;

/// <summary>Fills in documents for models that the editor makes from model files and meshes.</summary>
internal static class ModelDocImport
{
	const string DefaultMaterial = "materials/default.vmat";

	/// <summary>Draws everything in a model file, always or as one level of detail.</summary>
	public static void AddRenderMeshFile( ModelDocDocument document, string path, int lod = -1 )
	{
		var file = AddFile( document, "RenderMeshFile", "RenderMeshList", path );
		if ( lod < 0 ) return;

		file.Rename( $"LOD{lod}" );
		var group = document.CreateNode( "LODGroup", ModelDocEditorOperations.GetOrCreateList( document, "LODGroupList" ) );
		group.SetMember( "switch_threshold", lod * 50.0 );
		group.SetMember( "meshes", new Kv3ArrayValue { $"LOD{lod}" } );
	}

	public static void AddPhysicsMeshFile( ModelDocDocument document, string path ) => AddFile( document, "PhysicsMeshFile", "PhysicsShapeList", path );

	public static void AddPhysicsHullFile( ModelDocDocument document, string path ) => AddFile( document, "PhysicsHullFile", "PhysicsShapeList", path );

	static ModelDocNode AddFile( ModelDocDocument document, string kind, string list, string path ) =>
		ModelDocEditorOperations.CreateMeshFile( document, kind, list, ModelDocEditorOperations.NormalizePath( path ) );

	/// <summary>Makes collision of what's drawn.</summary>
	public static void AddPhysicsMeshFromRender( ModelDocDocument document ) =>
		document.CreateNode( "PhysicsMeshFromRender", ModelDocEditorOperations.GetOrCreateList( document, "PhysicsShapeList" ) );

	/// <summary>Makes a convex hull of each separate piece of what's drawn.</summary>
	public static void AddPhysicsHullFromRender( ModelDocDocument document ) =>
		document.CreateNode( "PhysicsHullFromRender", ModelDocEditorOperations.GetOrCreateList( document, "PhysicsShapeList" ) ).SetMember( "hull_mode", "HullPerElement" );

	/// <summary>Resizes every model file in the document.</summary>
	public static void SetImportScale( ModelDocDocument document, float scale )
	{
		var files = document.RootNode.SelfAndDescendants().Where( x => x.ClassName is "RenderMeshFile" or "PhysicsMeshFile" or "PhysicsHullFile" or "SkeletonFile" );
		foreach ( var file in files.ToArray() ) file.SetMember( "import_scale", scale );
	}

	/// <summary>Replaces every material of the model with one, or a plain one if it's null or empty.</summary>
	public static void SetMaterial( ModelDocDocument document, string material )
	{
		var group = MaterialGroup( document );
		group.SetMember( "use_global_default", true );
		group.SetMember( "global_default_material", string.IsNullOrWhiteSpace( material ) ? DefaultMaterial : material );
	}

	/// <summary>Replaces the materials there's something for, and keeps the rest.</summary>
	public static void SetMaterials( ModelDocDocument document, IEnumerable<(string From, string To)> replacements )
	{
		var group = MaterialGroup( document );
		group.SetMember( "use_global_default", false );
		group.SetMember( "remaps", new Kv3ArrayValue( replacements.Select( x => new Kv3ObjectValue { { "from", ModelFiles.FixedMaterial( x.From ) }, { "to", ModelFiles.FixedMaterial( x.To ) } } ) ) );
	}

	static ModelDocNode MaterialGroup( ModelDocDocument document ) => ModelDocEditorOperations.GetOrCreateChild( document, "DefaultMaterialGroup", "MaterialGroupList" );

	/// <summary>The materials of everything that's drawn, as the model files call them. Files that read as null are left out.</summary>
	public static List<string> MaterialsUsed( ModelDocDocument document, Func<string, SourceScene> read, Func<string, bool> exists )
	{
		var meshes = new List<SourceMesh>();
		foreach ( var file in document.RootNode.SelfAndDescendants().Where( x => x.ClassName == "RenderMeshFile" ) )
		{
			if ( read( file.Value.GetString( "filename" ) ) is { } scene ) meshes.AddRange( ModelMesh.Choose( scene, file.Value.Get( "import_filter" ), _ => { } ) );
		}
		return ModelSource.MaterialsUsed( meshes, x => ModelFiles.FixedMaterial( x.Resolve( exists ) ) );
	}

	/// <summary>Draws a mesh that's kept in the document itself, and says which collision it's for: "None", "Mesh", "Hull" or "All".</summary>
	public static void AddMesh( ModelDocDocument document, SourceMesh mesh, string physics )
	{
		if ( !document.Schema.TryGetBySerializedName( "RenderPrimitiveMesh", out var schema ) ) throw new InvalidOperationException( "ModelDoc has no RenderPrimitiveMesh" );

		var node = document.CreateNodeValue( schema, ModelDocEditorOperations.GetOrCreateList( document, "RenderMeshList" ) );

		// Added as they are, as SetMember would copy the whole mesh
		node.Value.Add( "physics_hint", physics );
		node.Value.Add( "mesh", PrimitiveMeshWriter.Write( mesh ) );
	}
}
