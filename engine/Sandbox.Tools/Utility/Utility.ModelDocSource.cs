using System;
using System.IO;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelTools;
using Sandbox.AssetCompiler.Sources;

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

	sealed record ReadSource( string Path, DateTime Written, WeakReference<SourceScene> Scene );

	// ModelDoc asks several things about the same file in a row
	static ReadSource lastSource;

	/// <summary>
	/// Reads a model file, by its full path or its path in the content folders. Throws
	/// <see cref="InvalidOperationException"/>, saying what's wrong with it, if that can't be done.
	/// </summary>
	internal static SourceScene ReadSourceFile( string filename )
	{
		if ( AssetCompilers.Mounts.Find( filename ) is not { } file ) throw new InvalidOperationException( $"{filename} isn't there" );
		try
		{
			var written = File.GetLastWriteTimeUtc( file.FullPath );
			if ( lastSource is { } last && last.Path == file.FullPath && last.Written == written && last.Scene.TryGetTarget( out var known ) ) return known;

			var scene = SourceFile.Read( file.RelativePath, File.ReadAllBytes( file.FullPath ), x => AssetCompilers.Mounts.Find( x ) is { } other ? File.ReadAllBytes( other.FullPath ) : null );
			lastSource = new( file.FullPath, written, new( scene ) );
			return scene;
		}
		catch ( Exception exception ) when ( exception is CompileException or IOException or UnauthorizedAccessException )
		{
			throw new InvalidOperationException( exception.Message, exception );
		}
	}

	/// <summary>Reads a model file, or logs why it can't and gives null.</summary>
	internal static SourceScene TryReadSourceFile( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) ) return null;
		try
		{
			return ReadSourceFile( filename );
		}
		catch ( InvalidOperationException exception )
		{
			Log.Warning( exception.Message );
			return null;
		}
	}

	public static IReadOnlyList<string> GetSourceMeshNames( string filename ) =>
		TryReadSourceFile( filename ) is { } scene ? ImportFilter.ShownNames( scene ) : [];

	public static IReadOnlyList<string> GetSourceMeshStreams( string filename ) =>
		TryReadSourceFile( filename ) is { } scene ? ModelSource.StreamNames( scene ) : [];

	public static IReadOnlyList<SourceBone> GetSourceSkeleton( string filename ) =>
		TryReadSourceFile( filename ) is { } scene ? ModelSource.Skeleton( scene ).ConvertAll( x => new SourceBone( x.Name, x.Parent, x.Local.Position, x.Local.Rotation.Angles() ) ) : [];

	public record struct SourceMeshGeometry( Vector3[] Positions, uint[] Indices )
	{
		public int TriangleCount => Indices.Length / 3;
	}

	// An empty mesh name reads every mesh in the file.
	public static SourceMeshGeometry GetSourceMeshGeometry( string filename, string meshName = "" )
	{
		var (positions, indices) = TryReadSourceFile( filename ) is { } scene ? ModelSource.Geometry( scene, meshName ) : ([], []);
		return new( positions, indices );
	}

	/// <summary>Makes a model of what's in a model file as it is, all in plain white. Null if there's nothing to see.</summary>
	internal static Model CreateSourcePreview( string filename )
	{
		if ( TryReadSourceFile( filename ) is not { } scene ) return null;

		var meshes = PreviewMesh.Create( scene );
		if ( meshes.Count == 0 ) return null;

		var material = Material.Load( "materials/dev/primary_white.vmat" );
		var builder = Model.Builder.WithName( filename );
		foreach ( var source in meshes )
		{
			var vertices = new Vertex[source.Positions.Length];
			for ( var i = 0; i < vertices.Length; i++ )
			{
				vertices[i] = new( source.Positions[i] )
				{
					Normal = source.Normals[i],
					Tangent = source.Tangents[i],
					TexCoord0 = new( source.TexCoords[i].x, source.TexCoords[i].y, 0, 0 ),
				};
			}
			var mesh = new Mesh( source.Name, material ) { Bounds = BBox.FromPoints( source.Positions ) };
			mesh.CreateVertexBuffer<Vertex>( vertices.Length, vertices );
			mesh.CreateIndexBuffer( source.Indices.Length, source.Indices );
			builder.AddMesh( mesh );
		}
		return builder.Create();
	}
}
