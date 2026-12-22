using NativeEngine;

namespace Editor;

public static partial class EditorUtility
{
	public record struct SourceBone( string Name, string ParentName, Vector3 Position, Angles Angles );

	// The mounted content path ModelDoc source references record.
	public static string GetModelDocSourcePath( string absolutePath )
	{
		if ( string.IsNullOrWhiteSpace( absolutePath ) || !System.IO.Path.IsPathFullyQualified( absolutePath ) )
			return null;

		return AssetSystem.FindByPath( absolutePath )?.Path ??
			(FileSystem.Content?.GetRelativePath( absolutePath ) ?? FileSystem.Mounted?.GetRelativePath( absolutePath ))?.TrimStart( '/' );
	}

	static bool modelDocServiceLoaded;

	/// <summary>
	/// Load what the ModelDoc bindings need, the first time one's used.
	/// </summary>
	internal static bool EnsureModelDocService() => modelDocServiceLoaded = modelDocServiceLoaded || IAssetSystem.LoadModelDocService();

	internal static List<string> ReadStrings( CUtlVectorString list )
	{
		var strings = new List<string>( list.Count() );
		for ( var index = 0; index < list.Count(); index++ )
			strings.Add( list.Element( index ) );

		return strings;
	}

	public static IReadOnlyList<string> GetSourceMeshNames( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return [];

		var list = CUtlVectorString.Create( 4, 4 );
		try
		{
			NativeEngine.ModelDoc.GetSourceMeshNames( filename, list );
			return ReadStrings( list ).Where( x => !string.IsNullOrWhiteSpace( x ) ).ToList();
		}
		finally
		{
			list.DeleteThis();
		}
	}

	public static IReadOnlyList<string> GetSourceMeshStreams( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return [];

		var list = CUtlVectorString.Create( 8, 8 );
		try
		{
			NativeEngine.ModelDoc.GetSourceMeshStreams( filename, list );
			return ReadStrings( list ).Where( x => !string.IsNullOrWhiteSpace( x ) ).ToList();
		}
		finally
		{
			list.DeleteThis();
		}
	}

	public static IReadOnlyList<SourceBone> GetSourceSkeleton( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return [];

		CUtlVectorString boneNames = default;
		CUtlVectorString parentNames = default;
		CUtlVectorVector positions = default;
		CUtlVectorVector angles = default;
		try
		{
			boneNames = CUtlVectorString.Create( 4, 4 );
			parentNames = CUtlVectorString.Create( 4, 4 );
			positions = CUtlVectorVector.Create( 4, 4 );
			angles = CUtlVectorVector.Create( 4, 4 );
			NativeEngine.ModelDoc.GetSourceSkeleton( filename, boneNames, parentNames, positions, angles );

			var names = ReadStrings( boneNames );
			var parents = ReadStrings( parentNames );
			var bones = new List<SourceBone>( names.Count );
			for ( var index = 0; index < names.Count; index++ )
			{
				var angle = angles.Element( index );
				bones.Add( new SourceBone( names[index], parents[index], positions.Element( index ), new Angles( angle.x, angle.y, angle.z ) ) );
			}

			return bones;
		}
		finally
		{
			if ( !angles.IsNull ) angles.DeleteThis();
			if ( !positions.IsNull ) positions.DeleteThis();
			if ( !parentNames.IsNull ) parentNames.DeleteThis();
			if ( !boneNames.IsNull ) boneNames.DeleteThis();
		}
	}

	public record struct SourceMeshGeometry( Vector3[] Positions, uint[] Indices )
	{
		public int TriangleCount => Indices.Length / 3;
	}

	// An empty mesh name reads every mesh in the file.
	public static SourceMeshGeometry GetSourceMeshGeometry( string filename, string meshName = "" )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return new SourceMeshGeometry( [], [] );

		CUtlVectorVector positions = default;
		CUtlVectorUInt32 indices = default;
		try
		{
			positions = CUtlVectorVector.Create( 64, 64 );
			indices = CUtlVectorUInt32.Create( 64, 64 );
			NativeEngine.ModelDoc.GetSourceMeshGeometry( filename, meshName ?? "", positions, indices );

			var vertices = new Vector3[positions.Count()];
			for ( var index = 0; index < vertices.Length; index++ )
				vertices[index] = positions.Element( index );

			var triangles = new uint[indices.Count()];
			for ( var index = 0; index < triangles.Length; index++ )
				triangles[index] = indices.Element( index );

			return new SourceMeshGeometry( vertices, triangles );
		}
		finally
		{
			if ( !indices.IsNull ) indices.DeleteThis();
			if ( !positions.IsNull ) positions.DeleteThis();
		}
	}
}
