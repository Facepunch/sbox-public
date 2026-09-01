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

	internal static bool EnsureModelDocService() => g_pToolFramework2.InitEngineTool( "modeldoc_service" );

	// Frees the list.
	internal static List<string> TakeStrings( CUtlVectorString list )
	{
		var strings = new List<string>( list.Count() );
		for ( var index = 0; index < list.Count(); index++ )
			strings.Add( list.Element( index ) );

		list.DeleteThis();
		return strings;
	}

	public static IReadOnlyList<string> GetSourceMeshNames( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return [];

		var list = CUtlVectorString.Create( 4, 4 );
		NativeEngine.ModelDoc.GetSourceMeshNames( filename, list );
		return TakeStrings( list ).Where( x => !string.IsNullOrWhiteSpace( x ) ).ToList();
	}

	public static IReadOnlyList<string> GetSourceMeshStreams( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return [];

		var list = CUtlVectorString.Create( 8, 8 );
		NativeEngine.ModelDoc.GetSourceMeshStreams( filename, list );
		return TakeStrings( list ).Where( x => !string.IsNullOrWhiteSpace( x ) ).ToList();
	}

	public static IReadOnlyList<SourceBone> GetSourceSkeleton( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) || !EnsureModelDocService() )
			return [];

		var boneNames = CUtlVectorString.Create( 4, 4 );
		var parentNames = CUtlVectorString.Create( 4, 4 );
		var positions = CUtlVectorVector.Create( 4, 4 );
		var angles = CUtlVectorVector.Create( 4, 4 );
		NativeEngine.ModelDoc.GetSourceSkeleton( filename, boneNames, parentNames, positions, angles );

		var names = TakeStrings( boneNames );
		var parents = TakeStrings( parentNames );
		var bones = new List<SourceBone>( names.Count );
		for ( var index = 0; index < names.Count; index++ )
		{
			var angle = angles.Element( index );
			bones.Add( new SourceBone( names[index], parents[index], positions.Element( index ), new Angles( angle.x, angle.y, angle.z ) ) );
		}

		positions.DeleteThis();
		angles.DeleteThis();
		return bones;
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

		var positions = CUtlVectorVector.Create( 64, 64 );
		var indices = CUtlVectorUInt32.Create( 64, 64 );
		NativeEngine.ModelDoc.GetSourceMeshGeometry( filename, meshName ?? "", positions, indices );

		var vertices = new Vector3[positions.Count()];
		for ( var index = 0; index < vertices.Length; index++ )
			vertices[index] = positions.Element( index );

		var triangles = new uint[indices.Count()];
		for ( var index = 0; index < triangles.Length; index++ )
			triangles[index] = indices.Element( index );

		positions.DeleteThis();
		indices.DeleteThis();
		return new SourceMeshGeometry( vertices, triangles );
	}
}
