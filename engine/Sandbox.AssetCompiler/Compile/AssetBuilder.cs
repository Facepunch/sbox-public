namespace Sandbox.AssetCompiler;

public enum BuildOutcome
{
	/// <summary>The compiled file was already what compiling it would make.</summary>
	Current,
	Compiled,
	Failed,

	/// <summary>The compiled file doesn't say what compiled files it read, so nothing here can tell.</summary>
	Unknown,
}

/// <summary>
/// Compiles assets to files beside their sources: first the ones whose compiled files they read, and only what's out of date.
/// For one asset at a time; a content build orders and records many.
/// </summary>
public sealed class AssetBuilder( CompileOptions options )
{
	readonly Dictionary<string, BuildOutcome> done = new( StringComparer.OrdinalIgnoreCase );
	readonly List<string> building = [];
	readonly List<CompileMessage> messages = [];
	readonly List<string> written = [];

	public CompileOptions Options { get; } = options with { DeclareChildren = true };

	public IReadOnlyList<CompileMessage> Messages => messages;

	/// <summary>Full paths of the files it wrote.</summary>
	public IReadOnlyList<string> Written => written;

	/// <summary>Leave a file that can't say what it read as it is, rather than compile it again.</summary>
	public bool LeaveUnknown { get; init; }

	/// <summary>Compiles a source if its compiled file isn't current, or whatever it is with <paramref name="force"/>.</summary>
	/// <param name="input">What to compile instead of the file.</param>
	public BuildOutcome Build( string source, byte[] input = null, bool force = false )
	{
		var file = Options.Mounts.Locate( source, null );
		if ( done.TryGetValue( file.FullPath, out var known ) ) return known;

		if ( building.Contains( file.FullPath, StringComparer.OrdinalIgnoreCase ) )
		{
			// The one that's being built already reads this one's compiled file as it is
			messages.Add( new( CompileSeverity.Warning, building[^1], $"{Path.GetFileName( building[^1] )} and {Path.GetFileName( file.FullPath )} read each other's compiled output" ) );
			return BuildOutcome.Current;
		}

		building.Add( file.FullPath );
		try
		{
			return done[file.FullPath] = BuildNow( file, input, force );
		}
		finally
		{
			building.RemoveAt( building.Count - 1 );
		}
	}

	BuildOutcome BuildNow( ContentFile file, byte[] input, bool force )
	{
		if ( !force && input is null )
		{
			var before = CompiledInfoOf( file );
			if ( before?.Info is not null )
			{
				// Anything else it names might have been read, and it can't say
				if ( LeaveUnknown && before.References.Count > 0 && !CurrentCheck.RecordsReads( before.Info ) ) return BuildOutcome.Unknown;

				var readable = CurrentCheck.RecordsReads( before.Info ) || before.References.Count == 0;
				if ( readable && BuildReads( before.Info ) && CurrentCheck.Check( Options, file.FullPath ).Current ) return BuildOutcome.Current;
			}
		}

		// What it reads now, which can be other files than last time, and more of them once those are built
		for ( var attempt = 0; ; attempt++ )
		{
			var describing = new CompileSession( Options with { Describing = true } );
			describing.Compile( file.FullPath, input );
			foreach ( var child in describing.Declared ) BuildChild( child );
			foreach ( var read in describing.Reads ) BuildRead( read.Source );

			var session = new CompileSession( Options );
			var compiled = session.Compile( file.FullPath, input );
			if ( compiled && session.Skipped ) return BuildOutcome.Current;

			// One it only found out about while compiling isn't what it should have read if building that changes it
			var late = session.Declared.Where( x => !done.ContainsKey( x.Source ) ).ToList();
			if ( attempt < 4 && late.Select( BuildChild ).ToList().Contains( BuildOutcome.Compiled ) ) continue;
			var missed = session.Reads.Where( x => !x.OrderOnly && !done.ContainsKey( x.Source ) ).ToList();
			if ( attempt < 4 && missed.Count > 0 && missed.Select( x => BuildRead( x.Source ) ).ToList().Contains( BuildOutcome.Compiled ) ) continue;

			messages.AddRange( session.Messages );
			if ( !compiled || session.Failed || session.Declared.Any( x => BuildChild( x ) == BuildOutcome.Failed ) ) return BuildOutcome.Failed;

			// It was made from the file one that failed left from before
			foreach ( var read in session.Reads.Where( x => !x.OrderOnly && BuildRead( x.Source ) == BuildOutcome.Failed ) )
			{
				messages.Add( new( CompileSeverity.Error, file.FullPath, $"{Path.GetFileName( read.Source )}, which it reads, failed to compile" ) );
				return BuildOutcome.Failed;
			}

			return Write( file.FullPath, session.Outputs ) ? BuildOutcome.Compiled : BuildOutcome.Failed;
		}
	}

	/// <summary>Compiles what an asset generates for itself and others that need the same.</summary>
	BuildOutcome BuildChild( DeclaredChild child )
	{
		if ( done.TryGetValue( child.Source, out var known ) ) return known;

		var fingerprint = CompileSession.Checksum( child.Data );
		if ( Options.KeepCurrentChildren && CurrentCheck.Check( Options, child.Source, asChild: true, fingerprint ).Current )
			return done[child.Source] = BuildOutcome.Current;

		var session = new CompileSession( Options );
		var compiled = session.Compile( child.Source, child.Data, fingerprint, asChild: true ) && !session.Failed;
		messages.AddRange( session.Messages );
		return done[child.Source] = compiled && Write( child.Source, session.Outputs ) ? BuildOutcome.Compiled : BuildOutcome.Failed;
	}

	Resources.CompiledInfo CompiledInfoOf( ContentFile file ) =>
		Options.CompilerFor( Path.GetExtension( file.FullPath ) ) is { } compiler ? Resources.CompiledInfo.Read( CurrentCheck.OutputPath( Options, file, compiler ) ) : null;

	bool BuildReads( Resources.EditInfo info )
	{
		foreach ( var input in info.Inputs )
		{
			if ( input.ReadSource is { } source && BuildRead( source ) == BuildOutcome.Failed ) return false;
		}
		return true;
	}

	/// <summary>
	/// Builds an asset another reads, by the path of its source or its name. One with no source, or in a folder that isn't
	/// compiled in, is used as it is.
	/// </summary>
	BuildOutcome BuildRead( string path )
	{
		var source = Options.Mounts.Find( path );
		if ( source is null && Options.CompilerFor( Path.GetExtension( path ) ) is { } compiler )
			source = compiler.SourceExtensions.Select( x => Options.Mounts.Find( Path.ChangeExtension( path, x ) ) ).FirstOrDefault( x => x is not null );
		return source is null || Options.Mounts.IsReadOnly( source ) ? BuildOutcome.Current : Build( source.FullPath );
	}

	/// <summary>Writes everything a compile made, or leaves it all as it was: files from two compiles don't go together.</summary>
	bool Write( string source, IReadOnlyList<CompiledOutput> outputs )
	{
		var before = new List<(string Path, byte[] Data)>();
		try
		{
			foreach ( var output in outputs )
			{
				var root = Options.Mounts.Mounts.LastOrDefault( x => string.Equals( x.Mod, output.Mod, StringComparison.OrdinalIgnoreCase ) )?.Path
					?? throw new CompileException( $"{output.Path} isn't in a content folder" );
				var path = Options.Mounts.OnDisk( root + output.Path );
				var data = File.Exists( path ) ? File.ReadAllBytes( path ) : null;
				WriteFile( path, output.Data );
				before.Add( (path, data) );
			}
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or CompileException )
		{
			messages.Add( new( CompileSeverity.Error, source, exception.Message ) );
			foreach ( var (path, data) in before ) Restore( path, data );
			return false;
		}
		written.AddRange( before.Select( x => x.Path ) );
		return true;
	}

	void Restore( string path, byte[] data )
	{
		try
		{
			if ( data is null ) File.Delete( path );
			else WriteFile( path, data );
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
		{
			messages.Add( new( CompileSeverity.Error, path, exception.Message ) );
			written.Add( path );
		}
	}

	/// <summary>Writes a file in one step, so nothing reads half of it.</summary>
	public static void WriteFile( string path, byte[] data )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		var temporary = $"{path}.{Environment.ProcessId:x}{Environment.CurrentManagedThreadId:x}.tmp";
		try
		{
			File.WriteAllBytes( temporary, data );
			for ( var attempt = 0; ; attempt++ )
			{
				try
				{
					if ( File.Exists( path ) && File.GetAttributes( path ).HasFlag( FileAttributes.ReadOnly ) ) File.SetAttributes( path, FileAttributes.Normal );
					File.Move( temporary, path, overwrite: true );
					return;
				}
				catch ( Exception exception ) when ( attempt < 10 && exception is IOException or UnauthorizedAccessException )
				{
					// Something has it open for a moment (the engine loading it, a virus scanner)
					Thread.Sleep( 20 );
				}
			}
		}
		finally
		{
			File.Delete( temporary );
		}
	}
}
