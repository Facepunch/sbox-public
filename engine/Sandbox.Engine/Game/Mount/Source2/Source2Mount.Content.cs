using Borealis.Source2.Resources;
using System.IO;

namespace Sandbox.Mounting;

public abstract partial class Source2Mount
{
	// Loaders keep their own mount lifetime. Refreshing the game can never redirect a read to a new archive.
	sealed class Content( Source2Mount mount ) : IDisposable
	{
		readonly BaseFileSystem files = mount.files;
		volatile List<VpkFile> archives = new();
		BaseFileSystem loose;
		bool hasNativeAnimations, hasVnmAnimations;

		public bool IsLoose => loose is not null;
		public bool IsDisposed => archives is null;

		public void Index( MountContext context, string path, string[] dependencies )
		{
			if ( files.DirectoryExists( path ) )
			{
				loose = files.CreateSubSystem( path );
				Register( context, loose.FindFile( "/", "*_c", recursive: true ) );
				return;
			}

			AddArchive( context, path );
			foreach ( var dependency in dependencies )
				if ( files.FileExists( dependency ) ) AddArchive( context, dependency );
		}

		void AddArchive( MountContext context, string path )
		{
			var archive = VpkFile.Open( path, name => files.OpenRead( name ), IncludeFolder );
			archives.Add( archive );
			Register( context, archive.Files );
		}

		static bool IncludeFolder( string extension, string folder )
		{
			// Keep the private dependencies of models and legacy animations available to the importer.
			if ( extension is "vmesh_c" or "vphys_c" or "vmorf_c" or "vagrp_c" or "vanim_c" ) return true;
			return ResourceKind( extension ) is not null && !folder.Equals( "panorama", StringComparison.OrdinalIgnoreCase )
				&& !folder.StartsWith( "panorama/", StringComparison.OrdinalIgnoreCase );
		}

		static ResourceType? ResourceKind( ReadOnlySpan<char> extension ) => extension switch
		{
			"vtex_c" => ResourceType.Texture,
			"vmat_c" => ResourceType.Material,
			"vmdl_c" => ResourceType.Model,
			"vsnd_c" => ResourceType.Sound,
			"vnmclip_c" or "anim_c" => ResourceType.AnimationClip,
			"vnmskel_c" or "skel_c" => ResourceType.AnimationSkeleton,
			_ => null
		};

		void Register( MountContext context, IEnumerable<string> paths )
		{
			foreach ( var path in paths )
			{
				var extension = Path.GetExtension( path.AsSpan() );
				if ( extension.IsEmpty || ResourceKind( extension[1..] ) is not { } type ) continue;
				if ( loose is not null && path.StartsWith( "panorama/", StringComparison.OrdinalIgnoreCase ) ) continue;
				// VMix graphs have the same extension as sounds, but no audio stream.
				if ( type == ResourceType.Sound && path.StartsWith( "sounds/graphs/", StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( Shadowed( path ) ) continue;

				var name = extension switch
				{
					".vnmclip_c" => Path.ChangeExtension( path, ".anim" ),
					".vnmskel_c" => Path.ChangeExtension( path, ".skel" ),
					_ => path[..^2]
				};

				// Only mixed formats can map different files to one .anim or .skel path.
				if ( type is ResourceType.AnimationClip or ResourceType.AnimationSkeleton )
				{
					if ( extension is ".vnmclip_c" or ".vnmskel_c" ) hasVnmAnimations = true;
					else hasNativeAnimations = true;
					if ( hasVnmAnimations && hasNativeAnimations && mount.FindResource( name ) is not null ) continue;
				}

				ResourceLoader loader = type switch
				{
					ResourceType.Model => new ModelAsset( this, path ),
					ResourceType.Sound => new SoundAsset( this, path ),
					ResourceType.AnimationClip or ResourceType.AnimationSkeleton => new AnimationAsset( this, path ),
					_ => new SurfaceAsset( this, path )
				};
				context.Add( type, name, loader );
			}
		}

		bool Shadowed( string path )
		{
			for ( int i = 0; i < archives.Count - 1; i++ )
				if ( archives[i].Contains( path ) ) return true;
			return false;
		}

		public byte[] ReadDependency( string path ) => Read( path + "_c" );

		public byte[] Read( string file )
		{
			var sources = archives;
			if ( sources is null ) return null;
			if ( loose is not null )
			{
				if ( !loose.FileExists( file ) ) return null;
				using var stream = loose.OpenRead( file );
				var bytes = new byte[stream.Length];
				stream.ReadExactly( bytes );
				return bytes;
			}
			foreach ( var archive in sources )
				if ( archive.Read( file ) is { } bytes ) return bytes;
			return null;
		}

		public void Dispose()
		{
			var sources = archives;
			archives = null;
			if ( sources is null ) return;
			foreach ( var archive in sources ) archive.Dispose();
		}
	}
}
