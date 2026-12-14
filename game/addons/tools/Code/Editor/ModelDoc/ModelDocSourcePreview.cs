using Sandbox.ModelDoc.Document;

namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	private readonly Dictionary<string, IReadOnlyList<EditorUtility.SourceBone>> _sourceSkeletons = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, IReadOnlyList<string>> _sourceMeshes = new( StringComparer.OrdinalIgnoreCase );

	private static readonly string[] s_sourceFileMembers = ["filename", "file", "source_filename"];

	private void DrawSourceReference( ModelDocNode node )
	{
		if ( !View.SourceSkeleton )
			return;

		var path = GetSourceFile( node );
		if ( string.IsNullOrWhiteSpace( path ) )
			return;

		using var scope = Gizmo.Scope( "SourceReference", _modelObject.WorldTransform );
		Gizmo.Draw.IgnoreDepth = true;

		var bones = GetSourceSkeleton( path );
		if ( bones.Count > 0 )
			DrawSourceSkeleton( bones, SourceToModel( node ) );

		var meshes = GetSourceMeshes( path );
		if ( meshes.Count == 0 )
			return;

		Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.7f );
		var anchor = _model is null || _model.IsError ? Vector3.Zero : _model.RenderBounds.Maxs;

		for ( var index = 0; index < meshes.Count; index++ )
			Gizmo.Draw.ScreenText( meshes[index], anchor, new Vector2( 8, index * 14 ), size: 11 );
	}

	private void DrawSourceSkeleton( IReadOnlyList<EditorUtility.SourceBone> bones, Func<Vector3, Vector3> toModel )
	{
		var world = new Dictionary<string, Transform>( StringComparer.OrdinalIgnoreCase );

		foreach ( var bone in bones )
		{
			var local = new Transform( bone.Position, bone.Angles );
			var transform = !string.IsNullOrWhiteSpace( bone.ParentName ) && world.TryGetValue( bone.ParentName, out var parent )
				? parent.ToWorld( local )
				: local;

			world[bone.Name] = transform;
			var position = toModel( transform.Position );

			if ( !string.IsNullOrWhiteSpace( bone.ParentName ) && world.TryGetValue( bone.ParentName, out var parentWorld ) )
			{
				Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.5f );
				Gizmo.Draw.Line( toModel( parentWorld.Position ), position );
			}

			Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.35f );
			Gizmo.Draw.LineSphere( position, 0.4f, 4 );

			if ( View.BoneNames )
			{
				Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.6f );
				Gizmo.Draw.ScreenText( bone.Name, position, new Vector2( 6, 0 ), size: 10 );
			}
		}
	}

	private static string GetSourceFile( ModelDocNode node )
	{
		foreach ( var member in s_sourceFileMembers )
		{
			if ( node.TryGetMember( member, out var value ) && value is Kv3StringValue { Value: { Length: > 0 } path } )
				return path;
		}

		return "";
	}

	private IReadOnlyList<EditorUtility.SourceBone> GetSourceSkeleton( string path )
	{
		if ( _sourceSkeletons.TryGetValue( path, out var cached ) )
			return cached;

		var bones = EditorUtility.GetSourceSkeleton( path );
		_sourceSkeletons[path] = bones;
		return bones;
	}

	private IReadOnlyList<string> GetSourceMeshes( string path )
	{
		if ( _sourceMeshes.TryGetValue( path, out var cached ) )
			return cached;

		var meshes = EditorUtility.GetSourceMeshNames( path );
		_sourceMeshes[path] = meshes;
		return meshes;
	}

	private readonly Dictionary<string, EditorUtility.SourceMeshGeometry> _sourceGeometry =
		new( StringComparer.OrdinalIgnoreCase );

	private const int SourceTriangleBudget = 8000;

	private void DrawSourceGeometry( ModelDocNode node )
	{
		if ( !View.SourceGeometry )
			return;

		var path = GetSourceFile( node );
		if ( string.IsNullOrWhiteSpace( path ) || !IsMeshReference( node ) )
			return;

		using var scope = Gizmo.Scope( "SourceGeometry", _modelObject.WorldTransform );
		Gizmo.Draw.IgnoreDepth = false;
		Gizmo.Draw.Color = Color.Green.WithAlpha( 0.35f );
		var toModel = SourceToModel( node );

		foreach ( var meshName in GetFilteredMeshNames( node, path ) )
		{
			var geometry = GetSourceGeometry( path, meshName );
			var indices = geometry.Indices;
			if ( indices.Length < 3 )
				continue;

			var triangles = indices.Length / 3;
			var stride = Math.Max( 1, triangles / SourceTriangleBudget );

			for ( var triangle = 0; triangle < triangles; triangle += stride )
			{
				var i = triangle * 3;
				var a = toModel( geometry.Positions[indices[i]] );
				var b = toModel( geometry.Positions[indices[i + 1]] );
				var c = toModel( geometry.Positions[indices[i + 2]] );

				Gizmo.Draw.Line( a, b );
				Gizmo.Draw.Line( b, c );
				Gizmo.Draw.Line( c, a );
			}
		}
	}

	// Same order as the compiler: import scale, rotation, translation, then every scale and mirror modifier
	private Func<Vector3, Vector3> SourceToModel( ModelDocNode node )
	{
		var importScale = ModelDocKv3Read.Number( node, "import_scale", 1 );
		var rotation = Rotation.From( new Angles( ModelDocKv3Read.Vector( node, "import_rotation", Vector3.Zero ) ) );
		var translation = ModelDocKv3Read.Vector( node, "import_translation", Vector3.Zero );

		var modifiers = ModifierScale();

		return point => (rotation * (point * importScale) + translation) * modifiers;
	}

	private Vector3 ModifierScale()
	{
		var modifiers = Vector3.One;
		foreach ( var modifier in _presenter.Document?.RootNode.SelfAndDescendants() ?? [] )
		{
			if ( modifier.ClassName != "ModelModifier_ScaleAndMirror" )
				continue;

			var scale = ModelDocKv3Read.Number( modifier, "scale", 1 );
			modifiers *= new Vector3(
				ModelDocKv3Read.Bool( modifier, "mirror_x" ) ? -scale : scale,
				ModelDocKv3Read.Bool( modifier, "mirror_y" ) ? -scale : scale,
				ModelDocKv3Read.Bool( modifier, "mirror_z" ) ? -scale : scale );
		}

		return modifiers;
	}

	private static bool IsMeshReference( ModelDocNode node ) =>
		node.ClassName.Contains( "MeshFile", StringComparison.Ordinal ) ||
		node.ClassName.Contains( "HullFile", StringComparison.Ordinal ) ||
		node.ClassName is "Mesh" or "RenderMeshFile" or "SkeletonFile";

	// With exclude_by_default the exception list is the include list, otherwise the exclude list
	private IEnumerable<string> GetFilteredMeshNames( ModelDocNode node, string path )
	{
		var filter = node.TryGetMember( "import_filter", out var value ) ? value as Kv3ObjectValue : null;
		var excludeByDefault = filter?.Find( "exclude_by_default" )?.Value
			is Kv3BooleanValue { Value: true };

		var listed = filter?.Find( "exception_list" )?.Value is Kv3ArrayValue array
			? array.Values.OfType<Kv3StringValue>().Select( x => x.Value ).ToHashSet( StringComparer.OrdinalIgnoreCase )
			: [];

		if ( listed.Count == 0 && !excludeByDefault )
		{
			yield return "";
			yield break;
		}

		if ( excludeByDefault )
		{
			foreach ( var name in listed )
				yield return name;

			yield break;
		}

		foreach ( var name in GetSourceMeshes( path ) )
		{
			if ( !listed.Contains( name ) )
				yield return name;
		}
	}

	private EditorUtility.SourceMeshGeometry GetSourceGeometry( string path, string meshName )
	{
		var key = $"{path}|{meshName}";
		if ( _sourceGeometry.TryGetValue( key, out var cached ) )
			return cached;

		var geometry = EditorUtility.GetSourceMeshGeometry( path, meshName );
		_sourceGeometry[key] = geometry;
		return geometry;
	}

	private void ForgetSourceCaches()
	{
		_sourceSkeletons.Clear();
		_sourceMeshes.Clear();
		_sourceGeometry.Clear();
	}
}
