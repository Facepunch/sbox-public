using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Editing;

public static class ModelDocEditorOperations
{
	public static IReadOnlyList<ModelDocNode> AddMeshes(
		ModelDocDocument document,
		ModelDocNode parent,
		IEnumerable<string> sourcePaths )
	{
		var paths = sourcePaths
			.Where( x => !string.IsNullOrWhiteSpace( x ) )
			.Select( NormalizePath )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
		if ( paths.Length == 0 )
			return [];

		var created = new List<ModelDocNode>();
		document.ExecuteEdit( "Add RenderMeshFile", _ =>
		{
			foreach ( var path in paths )
			{
				var node = document.CreateNode( "RenderMeshFile", parent );
				node.SetMember( "filename", new Kv3StringValue( path ) );
				created.Add( node );
			}
		} );

		return created;
	}

	public static void SortChildrenByName( ModelDocDocument document, ModelDocNode parent )
	{
		document.ExecuteEdit( "Sort Nodes In Folder", _ =>
		{
			var children = parent.GetChildrenValue();
			if ( children is null || children.Values.Count < 2 )
				return;

			var ordered = children.Values
				.Select( ( value, index ) => (value, index, name: GetNodeName( value )) )
				.OrderBy( x => x.name, StringComparer.OrdinalIgnoreCase )
				.ThenBy( x => x.index )
				.Select( x => x.value )
				.ToArray();

			children.Values.Clear();
			children.Values.AddRange( ordered );
			document.Validate();
		} );
	}

	public static void AddNamedReferences(
		ModelDocDocument document,
		ModelDocNode target,
		string memberName,
		IEnumerable<string> names )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( memberName );
		document.ExecuteEdit( $"Add {memberName}", _ => AddNamedReferencesInternal( target, memberName, names ) );
	}

	public static ModelDocNode GroupNode(
		ModelDocDocument document,
		ModelDocNode node,
		string folderName )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( folderName );
		var parent = node.Parent ?? throw new ModelDocEditException( node.Path, "The root node cannot be grouped." );
		ModelDocNode folder = null;

		document.ExecuteEdit( $"Group {node.ClassName}", _ =>
		{
			folder = document.CreateFolder( folderName.Trim(), parent );
			node.Reparent( folder );
		} );
		return folder;
	}

	public static void ReparentNode(
		ModelDocDocument document,
		ModelDocNode node,
		ModelDocNode newParent )
	{
		document.ExecuteEdit( $"Move {node.ClassName}", _ => node.Reparent( newParent ) );
	}

	public static bool CanReparentPhysicsShape( ModelDocNode node ) =>
		node is not null && GetShapeMembers( node.ClassName ) is not null;

	// Keeps the shape in place in model space.
	public static void ReparentPhysicsShape( ModelDocDocument document, ModelDocNode node, string newBone, Transform oldParent, Transform newParent )
	{
		if ( GetShapeMembers( node.ClassName ) is not { } members )
			throw new ModelDocEditException( node.Path, "Select a physics shape to reparent." );

		document.RequireOwnedNode( node );
		var attributes = document.Schema.GetInheritedAttributes( node.Schema.ClassName );
		Kv3Value ReadValue( string name )
		{
			if ( node.TryGetMember( name, out var value ) )
				return value;

			ModelDocKv3Bridge.TryGetDisplayDefault( attributes.FirstOrDefault( x => x.SerializedName == name ), out value );
			return value;
		}

		T Read<T>( string name, T fallback ) =>
			ModelDocKv3Bridge.ToClr( ReadValue( name ), name ) is T value ? value : fallback;

		void Set( string name, object value ) =>
			node.SetMember( name, ModelDocKv3Bridge.Rewrap( ReadValue( name ), ModelDocKv3Bridge.FromClr( value ) ) );

		var relative = newParent.ToLocal( oldParent );
		void MovePoint( string name ) => Set( name, relative.PointToWorld( Read( name, Vector3.Zero ) ) );

		Transform? importedOffset = null;
		if ( members.Point == "offset_origin" )
		{
			if ( !relative.Rotation.AlmostEqual( Rotation.Identity ) &&
				new[] { "align_origin_x_type", "align_origin_y_type", "align_origin_z_type" }.Any( axis => Read( axis, "None" ) != "None" ) )
				throw new ModelDocEditException( node.Path, "Disable Align Origin before reparenting to a differently rotated bone." );

			var scale = ModelDocKv3Bridge.ToClr( ReadValue( "import_scale" ), "import_scale" ) switch
			{
				float number => number,
				int number => number,
				_ => 1.0f
			};
			if ( !float.IsFinite( scale ) || scale == 0 )
				throw new ModelDocEditException( node.Path, "Import Scale must be finite and nonzero to reparent this shape." );

			var offset = new Transform( Read( "offset_origin", Vector3.Zero ) * scale, Read( "offset_angles", default( Angles ) ).ToRotation(), scale );
			// Non-recentered shapes apply the inverse parent bind pose before the scaled offset.
			var transformed = relative.ToWorld( offset );
			if ( !Read( "recenter_on_parent_bone", false ) )
				transformed = transformed.ToWorld( oldParent.ToLocal( newParent ) );

			transformed.Position /= scale;
			importedOffset = transformed;
		}

		document.ExecuteEdit( "Reparent Shape", _ =>
		{
			node.SetMember( "parent_bone", new Kv3StringValue( newBone ) );
			if ( members.Point is null )
				return;

			if ( importedOffset is { } transformed )
			{
				Set( "offset_origin", transformed.Position );
				Set( "offset_angles", transformed.Rotation.Angles() );
				return;
			}

			MovePoint( members.Point );
			if ( members.Endpoint is not null )
				MovePoint( members.Endpoint );
			if ( members.Rotation is { } name )
				Set( name, relative.RotationToWorld( Read( name, default( Angles ) ).ToRotation() ).Angles() );
		} );
	}

	private static (string Point, string Rotation, string Endpoint)? GetShapeMembers( string className ) => className switch
	{
		"PhysicsShapeBox" => ("origin", "angles", null),
		"PhysicsShapeSphere" => ("center", null, null),
		"PhysicsShapeCapsule" or "PhysicsShapeCylinder" => ("point0", null, "point1"),
		"PhysicsShapeHull" or "PhysicsShapeMesh" or "PhysicsHullFile" or "PhysicsMeshFile" => ("offset_origin", "offset_angles", null),
		// The compiler derives geometry from render meshes in the selected bone's space.
		"PhysicsHullFromRender" or "PhysicsMeshFromRender" => (null, null, null),
		_ => null
	};

	// Like native ImportFromModel: _lod<n> meshes become LOD groups, _col/_phys/_hull become physics shapes, the rest lands in one render mesh.
	public static void InitFromMesh(
		ModelDocDocument document,
		string meshPath,
		IEnumerable<string> meshNames )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( meshPath );

		document.ExecuteEdit( "Import Model", _ =>
		{
			AddMeshNodes( document, meshPath, meshNames );
			ModelDocImport.SetMaterial( document, null );
		} );
	}

	internal static void AddMeshNodes( ModelDocDocument document, string meshPath, IEnumerable<string> meshNames )
	{
		var path = NormalizePath( meshPath );
		var names = meshNames.Where( x => !string.IsNullOrWhiteSpace( x ) ).ToArray();

		var lodGroups = new Dictionary<int, ModelDocNode>();
		var lodMeshFiles = new Dictionary<int, ModelDocNode>();
		ModelDocNode defaultMeshFile = null;

		foreach ( var name in names )
		{
			if ( TryGetLodLevel( name, out var lod ) )
			{
				if ( !lodGroups.TryGetValue( lod, out var lodGroup ) )
				{
					lodGroup = document.CreateNode( "LODGroup", GetOrCreateList( document, "LODGroupList" ) );
					lodGroup.SetMember( "switch_threshold", new Kv3DoubleValue( lod * 50.0 ) );
					lodGroups[lod] = lodGroup;
				}

				if ( !lodMeshFiles.TryGetValue( lod, out var lodMeshFile ) )
				{
					lodMeshFile = CreateMeshFile( document, "RenderMeshFile", "RenderMeshList", path );
					lodMeshFile.Rename( $"LOD{lod}" );
					lodMeshFiles[lod] = lodMeshFile;
				}

				IncludeComponent( lodMeshFile, name );
				AddNamedReferencesInternal( lodGroup, "meshes", [$"LOD{lod}"] );
				continue;
			}

			if ( name.EndsWith( "_col", StringComparison.OrdinalIgnoreCase ) ||
				name.EndsWith( "_phys", StringComparison.OrdinalIgnoreCase ) )
			{
				IncludeComponent( CreateMeshFile( document, "PhysicsMeshFile", "PhysicsShapeList", path ), name );
				continue;
			}

			if ( name.EndsWith( "_hull", StringComparison.OrdinalIgnoreCase ) )
			{
				IncludeComponent( CreateMeshFile( document, "PhysicsHullFile", "PhysicsShapeList", path ), name );
				continue;
			}

			defaultMeshFile ??= CreateMeshFile( document, "RenderMeshFile", "RenderMeshList", path );
			IncludeComponent( defaultMeshFile, name );
		}

		if ( names.Length == 0 )
			CreateMeshFile( document, "RenderMeshFile", "RenderMeshList", path );
	}

	private static bool TryGetLodLevel( string name, out int lod )
	{
		lod = 0;
		var marker = name.LastIndexOf( "_lod", StringComparison.OrdinalIgnoreCase );
		if ( marker < 0 )
			return false;

		var digits = name[(marker + 4)..];
		var end = 0;
		while ( end < digits.Length && char.IsAsciiDigit( digits[end] ) )
			end++;

		return end > 0 && int.TryParse( digits[..end], out lod ) && lod is >= 0 and < 8;
	}

	internal static ModelDocNode CreateMeshFile(
		ModelDocDocument document,
		string serializedClass,
		string listClass,
		string path )
	{
		var node = document.CreateNode( serializedClass, GetOrCreateList( document, listClass ) );
		node.SetMember( "filename", new Kv3StringValue( path ) );
		return node;
	}

	private static void IncludeComponent( ModelDocNode node, string name )
	{
		var filter = node.TryGetMember( "import_filter", out var existing ) && existing is Kv3ObjectValue value
			? value
			: new Kv3ObjectValue();

		filter.Members.RemoveAll( x => x.Name == "exclude_by_default" );
		filter.Members.Add( new Kv3Member( "exclude_by_default", new Kv3BooleanValue( true ) ) );

		var include = filter.Find( "exception_list" )?.Value as Kv3ArrayValue;
		if ( include is null )
		{
			include = new Kv3ArrayValue();
			filter.Members.Add( new Kv3Member( "exception_list", include ) );
		}

		if ( !include.Values.OfType<Kv3StringValue>().Any( x => x.Value == name ) )
			include.Values.Add( new Kv3StringValue( name ) );

		node.SetMember( "import_filter", filter );
	}

	private static void AddNamedReferencesInternal(
		ModelDocNode target,
		string memberName,
		IEnumerable<string> names )
	{
		var incoming = names
			.Where( x => !string.IsNullOrWhiteSpace( x ) )
			.Select( x => x.Trim() )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
		if ( incoming.Length == 0 )
			return;

		var values = target.TryGetMember( memberName, out var existing )
			? existing as Kv3ArrayValue ?? throw new ModelDocEditException(
				target.Path, $"Member '{memberName}' must be an array." )
			: new Kv3ArrayValue();

		var present = values.Values
			.OfType<Kv3StringValue>()
			.Select( x => x.Value )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var name in incoming )
		{
			if ( present.Add( name ) )
				values.Values.Add( new Kv3StringValue( name ) );
		}

		target.SetMember( memberName, values );
	}

	internal static ModelDocNode GetOrCreateList( ModelDocDocument document, string className ) =>
		document.RootNode.SelfAndDescendants().FirstOrDefault( node => node.ClassName == className )
		?? document.CreateNode( className, document.RootNode );

	internal static ModelDocNode GetOrCreateChild( ModelDocDocument document, string className, string listClass ) =>
		document.RootNode.SelfAndDescendants().FirstOrDefault( node => node.ClassName == className )
		?? document.CreateNode( className, GetOrCreateList( document, listClass ) );

	internal static string NormalizePath( string path ) => path.Trim().Replace( '\\', '/' );

	private static string GetNodeName( Kv3Value value )
	{
		if ( value is not Kv3ObjectValue node )
			return "";

		foreach ( var memberName in new[] { "name", "node_name", "_class" } )
		{
			if ( node.Find( memberName )?.Value is Kv3StringValue text )
				return text.Value;
		}

		return "";
	}
}
