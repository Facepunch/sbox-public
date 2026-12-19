using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Local shader sources retain their filenames. Hash-named package files are copied under <c>.source2/gamesources</c>
/// with their original paths so imports and adjacent compiled shaders resolve.
/// </summary>
internal sealed partial class BorealisVulkanRenderBackend
{

	// Concurrent lookups share one layout per mount and folder. Mount changes and shader writes invalidate it.
	static readonly ConditionalWeakTable<BaseFileSystem, ConcurrentDictionary<string, Layout>> laidOut = new();

	sealed record Layout( long Mounts, long Written, Lazy<LaidOut> Work );

	static long sourcesWritten;

	/// <summary>Invalidates cached folder layouts when a shader source or include changes.</summary>
	internal static void SourceWritten( string path )
	{
		if ( Borealis.Shaders.ShaderLibrary.IsShaderSource( path ) ) Interlocked.Increment( ref sourcesWritten );
	}

	/// <summary>
	/// Invalidate layouts before notifying the shader library so lookups in the new generation see the new files.
	/// </summary>
	internal static void ShaderFileWritten( string path, Action<string> library )
	{
		SourceWritten( path );
		library( path );
	}

	sealed record LaidOut( string Target, Dictionary<string, (string Full, long Length, long Ticks)> Sources )
	{
		// Package files can change in place without a mount change.
		public bool Holds( string name, string full )
		{
			if ( !Sources.TryGetValue( name, out var source ) || !string.Equals( source.Full, full, StringComparison.OrdinalIgnoreCase ) ) return false;
			var info = new FileInfo( full );
			return info.Exists && info.Length == source.Length && info.LastWriteTimeUtc.Ticks == source.Ticks;
		}
	}

	/// <summary>
	/// Package filenames on disk are hashes. Use the mounted name for the extension and check compiled files for Slang
	/// content. A failed read needs a retry, unlike a legacy compile.
	/// </summary>
	static bool? IsModuleFile( string name, string full )
	{
		if ( !name.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) ) return true;

		try
		{
			using var stream = File.OpenRead( full );
			Span<byte> header = stackalloc byte[4];
			stream.ReadExactly( header );
			return Borealis.Slang.ShaderFormat.IsSlangCompiled( header );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	/// <summary>Cache version for mount changes and replacements of the game or menu file system.</summary>
	internal static long MountsVersion() => ((long)BaseFileSystem.MountChanges << 32)
		| (uint)HashCode.Combine( RuntimeHelpers.GetHashCode( Sandbox.Engine.GlobalContext.Game?.FileMount ),
			RuntimeHelpers.GetHashCode( Sandbox.Engine.GlobalContext.Menu?.FileMount ) );

	/// <summary>Resolves a mounted shader source. A mount read or layout failure marks the result for retry.</summary>
	internal static string MountedSource( string path, out bool failed )
	{
		failed = false;
		foreach ( var context in (Sandbox.Engine.GlobalContext[])[Sandbox.Engine.GlobalContext.Game, Sandbox.Engine.GlobalContext.Menu] )
		{
			if ( context?.FileMount is not { } mount ) continue;
			string full;
			try
			{
				if ( !mount.FileExists( path ) || (full = mount.GetFullPath( path )) is null ) continue;
			}
			catch ( IOException )
			{
				// The mount can change during lookup.
				failed = true;
				continue;
			}

			if ( string.Equals( Path.GetFileName( full ), Path.GetFileName( path ), StringComparison.OrdinalIgnoreCase ) ) return full;
			var laid = LayOut( mount, path, full, out var layoutFailed );
			failed |= layoutFailed;
			return laid;
		}

		return null;
	}

	/// <summary>
	/// Copies a package shader folder with its relative paths intact. Returns null if a source changes or disappears during
	/// the copy.
	/// </summary>
	internal static string LayOut( BaseFileSystem mount, string path, string full, out bool failed )
	{
		// A legacy compile is never copied into a Slang source folder. Don't resolve every mounted
		// shader and include just to return a path that won't exist.
		var module = IsModuleFile( path, full );
		if ( module != true )
		{
			failed = module is null;
			return null;
		}

		path = path.Replace( '\\', '/' );
		var folder = Path.GetDirectoryName( path )?.Replace( '\\', '/' ) ?? "";
		var name = Path.GetFileName( path );
		var mounts = MountsVersion();
		var written = Interlocked.Read( ref sourcesWritten );
		var folders = laidOut.GetValue( mount, _ => new( StringComparer.OrdinalIgnoreCase ) );
		var layout = folders.GetOrAdd( folder, _ => New( mount, folder, mounts, written ) );
		if ( layout.Mounts != mounts || layout.Written != written ) layout = Replace( mount, folders, folder, layout, mounts, written );
		var done = Run( folders, folder, layout );

		// Retry once if a source changed without a write notification.
		if ( done is not null && !done.Holds( name, full ) ) done = Run( folders, folder, Replace( mount, folders, folder, layout, mounts, written ) );
		failed = done is null;
		return done is null ? null : Path.Combine( done.Target, name );
	}

	static Layout New( BaseFileSystem mount, string folder, long mounts, long written ) => new( mounts, written, new( () => CopySources( mount, folder ) ) );

	// Keep the winning layout if another lookup replaced the stale entry first.
	static Layout Replace( BaseFileSystem mount, ConcurrentDictionary<string, Layout> folders, string folder, Layout stale, long mounts, long written )
	{
		var fresh = New( mount, folder, mounts, written );
		return folders.TryUpdate( folder, fresh, stale ) ? fresh : folders.GetOrAdd( folder, fresh );
	}

	// Remove failed work so a later lookup can retry.
	static LaidOut Run( ConcurrentDictionary<string, Layout> folders, string folder, Layout layout )
	{
		try
		{
			return layout.Work.Value;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			folders.TryRemove( new KeyValuePair<string, Layout>( folder, layout ) );
			return null;
		}
	}

	static LaidOut CopySources( BaseFileSystem mount, string folder )
	{
		var files = new List<(string Name, string Full, long Length, long Ticks)>();
		foreach ( var found in mount.FindFile( folder, "*", recursive: true ) )
		{
			if ( !Borealis.Shaders.ShaderLibrary.IsShaderSource( found ) ) continue;
			if ( mount.GetFullPath( $"{folder}/{found}" ) is not { } full ) continue;

			var info = new FileInfo( full );
			if ( !info.Exists ) throw new FileNotFoundException( $"Shader source {found} went while its folder was laid out", full );
			files.Add( (found.Replace( '\\', '/' ), full, info.Length, info.LastWriteTimeUtc.Ticks) );
		}

		files.Sort( ( a, b ) => StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name ) );
		var identity = folder + "\n" + string.Join( "\n", files.Select( f => FormattableString.Invariant( $"{f.Name}|{f.Full}|{f.Length}|{f.Ticks}" ) ) );
		var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( identity ) ) )[..16].ToLowerInvariant();
		var target = Path.Combine( EngineFileSystem.Root.GetFullPath( "/.source2/gamesources" ), hash, folder );
		var sources = new Dictionary<string, (string Full, long Length, long Ticks)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, full, length, ticks) in files )
		{
			sources[name] = (full, length, ticks);
			var copy = Path.Combine( target, name );
			if ( File.Exists( copy ) ) continue;

			if ( IsModuleFile( name, full ) != true ) continue;
			Directory.CreateDirectory( Path.GetDirectoryName( copy ) );

			// Publish complete files atomically. Concurrent layouts of the same sources can share the winning copy.
			var temporary = $"{copy}.{Guid.NewGuid():N}.tmp";
			try
			{
				File.Copy( full, temporary );
				var current = new FileInfo( full );
				if ( !current.Exists || current.Length != length || current.LastWriteTimeUtc.Ticks != ticks )
					throw new IOException( $"Shader source changed while copying {full}" );

				try
				{
					File.Move( temporary, copy );
				}
				catch ( IOException ) when ( File.Exists( copy ) )
				{
				}
			}
			finally
			{
				File.Delete( temporary );
			}
		}

		return new LaidOut( target, sources );
	}
}
