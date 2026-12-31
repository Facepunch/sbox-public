using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler;

/// <param name="Current">Compiling the source would make the same file again.</param>
/// <param name="Reason">Why it isn't current.</param>
/// <param name="CompiledPath">Full path of the compiled file, or null if there's none.</param>
/// <param name="Info">What the file was built from, or null if it doesn't say.</param>
public sealed record CheckResult( bool Current, string Reason, string CompiledPath = null, EditInfo Info = null );

/// <summary>Whether compiled files are what compiling their sources would make now, by what they say they were built from.</summary>
public static class CurrentCheck
{
	/// <summary>
	/// Checks a source's compiled file against the files, settings and compilers there are now. Compiled files it read are
	/// checked as they are, so bring those up to date first. Ones generated for it have no source to do that from, and are
	/// checked with it.
	/// </summary>
	public static CheckResult Check( CompileOptions options, string source, bool asChild = false, uint inputFingerprint = 0 )
	{
		var file = options.Mounts.Locate( source, null );
		var compiler = options.CompilerFor( Path.GetExtension( file.FullPath ) );
		if ( compiler is null ) return new( false, $"Nothing compiles {Path.GetExtension( file.FullPath )} files" );

		var path = OutputPath( options, file, compiler );
		if ( !File.Exists( path ) ) return new( false, "It was never compiled" );

		var info = CompiledInfo.Read( path )?.Info;
		if ( info is null ) return new( false, "Its compiled file doesn't say what it was built from", path );

		CheckResult Stale( string why ) => new( false, why, path, info );

		foreach ( var (name, _) in compiler.Versions )
		{
			if ( !info.Special.Exists( x => x.Name == name ) ) return Stale( $"It was built without {name}" );
		}

		foreach ( var special in info.Special )
		{
			if ( options.Fingerprint( special.Compiler, special.Name, special.Data ) is not { } now ) return Stale( $"Nothing knows {special.Name} of {special.Compiler}" );
			if ( now != special.Fingerprint ) return Stale( $"{special.Name} changed" );
		}

		foreach ( var argument in info.Arguments )
		{
			if ( CompileContext.CurrentFingerprint( options, argument, inputFingerprint ) != argument.Fingerprint ) return Stale( $"The setting {argument.Name} changed" );
		}

		foreach ( var input in info.Inputs.Concat( info.MoreInputs ) )
		{
			var found = options.Mounts.Find( input.Path );
			if ( (found is not null) != input.Flags.HasFlag( InputFlags.Exists ) ) return Stale( found is null ? $"{input.Path} is gone" : $"{input.Path} is new" );
			if ( found is not null && CompileSession.Checksum( ReadFile( options, found.FullPath ) ) != input.Checksum ) return Stale( $"{input.Path} changed" );
			if ( found is not null && CheckGenerated( options, input, found ) is { Current: false } generated ) return Stale( $"{input.Path}: {generated.Reason}" );
		}

		foreach ( var child in info.Children )
		{
			if ( options.Mounts.Find( child + "_c" ) is null ) return Stale( $"{child}, which it makes, is gone" );
		}

		if ( info.Inputs.Count + info.MoreInputs.Count == 0 && inputFingerprint == 0 ) return Stale( "It doesn't say what it was built from" );
		return new( true, null, path, info );
	}

	/// <summary>Checks a compiled file that was generated for whatever needs it. Null for any other file.</summary>
	static CheckResult CheckGenerated( CompileOptions options, EditInput input, ContentFile file )
	{
		if ( input.ReadSource is not { } source || options.Mounts.Find( source ) is not null ) return null;
		if ( CompiledInfo.Read( file.FullPath )?.Info is not { } info || !info.IsGenerated ) return null;

		// What it was given was in the source of what needs it
		var given = info.Arguments.Find( x => x.Name == CompileContext.InputArgument )?.Fingerprint ?? 0;
		return Check( options, file.FullPath[..^2], asChild: true, given );
	}

	static byte[] ReadFile( CompileOptions options, string path ) => options.Overlay?.Invoke( path ) ?? File.ReadAllBytes( path );

	/// <summary>Whether a compiled file lists the compiled files it read. Ones made before they were recorded don't.</summary>
	public static bool RecordsReads( EditInfo info ) => info.Special.Exists( x => CompileSession.IsCompiledReadsMarker( x.Compiler, x.Name ) );

	/// <summary>Where a source's compiled file goes when it's compiled in place.</summary>
	public static string OutputPath( CompileOptions options, ContentFile source, TypeCompiler compiler )
	{
		var root = options.Mounts.Mounts.LastOrDefault( x => x.Mod == source.Mod && source.FullPath.StartsWith( x.Path, StringComparison.OrdinalIgnoreCase ) )?.Path;
		return options.Mounts.OnDisk( root is null ? Path.ChangeExtension( source.FullPath, compiler.Extension ) + "_c" : root + Path.ChangeExtension( source.RelativePath, compiler.Extension ) + "_c" );
	}
}
