namespace Sandbox.ContentBuild;

/// <summary>
/// Compiles one asset at a time, in its own process or in the editor. It never compiles anything but the
/// asset it is given (generated children stay inside it, or are declared as sources of their own) and reports what
/// the compile read, so the build can check its order and decide next time whether the outputs are still current.
/// </summary>
public interface IAssetCompiler
{
	/// <summary>Discover shader sources under the build locks, before inventory and material description.</summary>
	IReadOnlySet<string> PrepareShaders() => new HashSet<string>();

	/// <summary>
	/// How sources with this extension (".vmat") are built, and the extension of their primary output (".vmat_c").
	/// </summary>
	AssetKind Classify( string sourceExtension, out string outputExtension );

	/// <summary>
	/// Compiles <see cref="CompileJob.Source"/>, writing every output under <see cref="CompileJob.Staging"/>
	/// as staging/&lt;mod&gt;/&lt;root-relative path&gt;. Published outputs of every mounted root stay
	/// visible to it. See <see cref="JobMode"/> for the other two things it can be asked.
	/// </summary>
	CompileResult Compile( CompileJob job, CancellationToken token );

	/// <summary>
	/// The current fingerprint of each special dependency (compiler versions, shader versions), or null
	/// where it can't be calculated.
	/// </summary>
	IReadOnlyList<uint?> Fingerprints( IReadOnlyList<SpecialDependency> dependencies );

	/// <summary>
	/// These outputs were just published or removed, before anything that reads them starts: nothing may give a later job
	/// what it loaded of them before.
	/// </summary>
	void Published( IReadOnlyList<string> paths ) { }

	/// <summary>
	/// Let go of anything kept between jobs (worker processes). Whoever made the compiler says when.
	/// </summary>
	void Finished() { }
}

public enum AssetKind
{
	/// <summary>Not compiled: an input of other assets, or something else entirely.</summary>
	None,

	/// <summary>Compiled by the engine, but not by this builder yet. Reported, never silently skipped.</summary>
	Unsupported,

	/// <summary>Audited: reads no other asset's compiled output.</summary>
	Compiled,

	/// <summary>A shader archive, scheduled before equally ready resource jobs.</summary>
	Shader,

	/// <summary>Reads other assets' compiled outputs; describing it lists them before it compiles.</summary>
	Described,
}

public enum JobMode
{
	Compile,

	/// <summary>Report the compiled outputs the current source would read; write nothing.</summary>
	Describe,

	/// <summary>
	/// Report what the existing output was built from if it is all still current; compile nothing. Fails
	/// if there is no current output. A root built before this builder existed starts from these.
	/// </summary>
	Adopt,
}

/// <param name="Root">The root the source is in.</param>
/// <param name="Mounts">What the build mounts (<see cref="BuildRequest.Mounts"/>), for a compiler that has to mount it itself.</param>
/// <param name="Source">Absolute path of the source file.</param>
/// <param name="Staging">Empty directory the compile writes into.</param>
/// <param name="Input">For a child source (<see cref="ChildSource"/>), what to compile <paramref name="Source"/> from
/// instead of the source itself, as the compile that declared it would have made the child.</param>
public sealed record CompileJob( ContentRoot Root, IReadOnlyList<(string Mod, string Path)> Mounts, string Source, string Staging, IReadOnlyList<string> CompilerArgs, JobMode Mode = JobMode.Compile, JobInput Input = null );

/// <param name="Outputs">Absolute paths of everything written, under the staging directory.</param>
/// <param name="Inputs">Every file read, with the checksum the compile saw, including optional ones that didn't exist.</param>
/// <param name="Arguments">Names of the compiler arguments the compile asked for.</param>
/// <param name="Prerequisites">Other assets' compiled outputs the compile read.</param>
/// <param name="Sources">Children the compile would make from bytes, which the build compiles as sources of their own.</param>
/// <param name="Covered">Files a special dependency stands for (<see cref="BuildReportParser.SpecialPath"/>), which the compile read
/// through it rather than as inputs: the record checks them by its fingerprint, though a change to one while compiling still
/// counts. Another read of the same file is an input of its own, checked by its bytes.</param>
public sealed record CompileResult(
	bool Success,
	string Log,
	IReadOnlyList<string> Outputs,
	IReadOnlyList<InputFact> Inputs,
	IReadOnlyList<SpecialDependency> Special,
	IReadOnlyList<string> Arguments,
	IReadOnlyList<PrerequisiteRead> Prerequisites,
	IReadOnlyList<ChildSource> Sources = null,
	IReadOnlyList<string> Covered = null );

/// <param name="Path">Absolute path, as the compiler resolved it.</param>
/// <param name="Exists">False for an optional input that wasn't there; it matters if it appears.</param>
/// <param name="Checksum">Low 32 bits of the file's XXH3-64.</param>
/// <param name="Game">Another asset's compiled output that was read, which records keep as a prerequisite.</param>
public sealed record InputFact( string Path, bool Exists, uint Checksum, bool Game = false );

public sealed record SpecialDependency( string Compiler, uint Data, string Name, uint Fingerprint )
{
	public const string MaterialShader = "SlangMaterialCompiler";
	public const string MaterialShaderVersion = "2";

	// The module is the first field after the version in SlangMaterialCompiler.ShaderDependency.
	internal string ShaderSource() =>
		Compiler == MaterialShader && Name.Split( '|', 3 ) is [MaterialShaderVersion, var path, _]
			? Path.GetFullPath( Uri.UnescapeDataString( path ) ) : null;
}

/// <param name="Source">Absolute path of the source whose compiled output is read.</param>
/// <param name="Compiled">Absolute path of the compiled file that was there to read, or null.</param>
/// <param name="OrderOnly">Built first, but its contents changing doesn't make the reader stale.</param>
public sealed record PrerequisiteRead( string Source, string Compiled, bool OrderOnly = false );

/// <summary>
/// A child a compile would make from bytes (a material's generated texture), which every compile that makes it
/// declares instead. The build compiles it once, as a source of its own named by its path, and the compiles that
/// declare it read the built one. A name stands for one child: any declaration's bytes make it.
/// </summary>
/// <param name="Source">Absolute path the child is compiled as; no file is there.</param>
/// <param name="Fingerprint">What stands for the bytes in its output (<see cref="JobInput.Fingerprint"/>).</param>
public sealed record ChildSource( string Source, uint Fingerprint, byte[] Bytes );

/// <summary>
/// A child source's bytes, in a file, and what stands for them in its output: the job compiles it as the compile that
/// declared it would have made the child.
/// </summary>
public sealed record JobInput( string File, uint Fingerprint )
{
	/// <summary>As a worker request carries it.</summary>
	public static string[] Fields( JobInput input ) => input is null ? ["", "0"] : [input.File, $"{input.Fingerprint:x}"];

	public static JobInput Parse( string file, string fingerprint ) => file.Length == 0 ? null : new( file, uint.Parse( fingerprint, System.Globalization.NumberStyles.HexNumber ) );
}

/// <summary>
/// The tab-separated facts resourcecompiler reports for a build (ResourceCompilerContext::ReportBuildFact),
/// between a "buildreport 1" header and a "result 0|1" trailer. Anything else fails the job: a crashed
/// or truncated compile mustn't look like one that read nothing.
/// </summary>
public static class BuildReportParser
{
	public static CompileResult Parse( IEnumerable<string> lines, bool success, string log )
	{
		var outputs = new List<string>();
		var inputs = new List<InputFact>();
		var special = new List<SpecialDependency>();
		var arguments = new List<string>();
		var prerequisites = new List<PrerequisiteRead>();
		var sources = new List<ChildSource>();
		CompileResult Malformed( string why ) => new( false, $"malformed build report: {why}\n{log}", [], [], [], [], [] );

		var list = lines.Select( x => x.TrimEnd( '\r', '\0' ) ).Where( x => x.Length > 0 ).ToList();
		if ( list.Count < 2 || list[0] != "buildreport\t1" ) return Malformed( "no header" );
		if ( list[^1] is not ("result\t0" or "result\t1") ) return Malformed( "no result" );

		foreach ( var line in list.Skip( 1 ).SkipLast( 1 ) )
		{
			var f = line.Split( '\t' );
			var ok = (f[0], f.Length) switch
			{
				("output", 2 ) => Add( outputs, Path.GetFullPath( f[1] ) ),
				("input", 4 ) => Add( inputs, new InputFact( f[3], (Hex( f[1] ) & 2) != 0, Hex( f[2] ), (Hex( f[1] ) & 4) != 0 ) ),
				("special", 5 ) => Add( special, new SpecialDependency( f[1], uint.Parse( f[2] ), f[4], Hex( f[3] ) ) ),
				("arg", 2 ) => Add( arguments, f[1] ),
				("prereq", 3 or 4 ) => f[1].Length == 0 || (f.Length == 3 || f[3] == "order") && Add( prerequisites, new PrerequisiteRead( f[1], f[2].Length > 0 ? Path.GetFullPath( f[2] ) : null, f.Length == 4 ) ),
				("source", 4 ) => Add( sources, new ChildSource( Path.GetFullPath( f[1] ), Hex( f[2] ), Convert.FromHexString( f[3] ) ) ),
				_ => false,
			};
			if ( !ok ) return Malformed( line );
		}

		return new CompileResult( success && list[^1] == "result\t1", log, outputs, inputs, special, arguments, prerequisites, sources );
	}

	/// <summary>
	/// The file beside a job's report with what its managed compiles report that native doesn't: the special dependencies
	/// they registered in place of a read (a material's on what it reads of its shader, rather than the shader's bytes), each
	/// with the file it stands for, and the children they declared rather than compiled (a material's generated textures).
	/// The report is native's: that read isn't an input there, and any other read of the file is.
	/// </summary>
	public static string SpecialPath( string report ) => $"{report}.special";

	/// <summary>A line of <see cref="SpecialPath"/>: the dependency as a report's <c>special</c> line, then the input it stands for.</summary>
	public static string SpecialLine( SpecialDependency dependency, string covers ) => $"special\t{dependency.Compiler}\t{dependency.Data}\t{dependency.Fingerprint:x8}\t{dependency.Name}\t{covers}";

	/// <summary>A line of <see cref="SpecialPath"/>: a declared child as a report's <c>source</c> line.</summary>
	public static string SourceLine( ChildSource child ) => $"source\t{child.Source}\t{child.Fingerprint:x8}\t{Convert.ToHexString( child.Bytes )}";

	/// <summary>
	/// A result with the special dependencies of <see cref="SpecialPath"/>'s lines, and the files they stand for as
	/// <see cref="CompileResult.Covered"/>, and the children declared there, each a read of the built one as a native
	/// declaration is. A line it can't read fails the job, as a report's would.
	/// </summary>
	public static CompileResult WithSpecial( CompileResult result, IEnumerable<string> lines )
	{
		var special = new List<SpecialDependency>( result.Special );
		var covered = new List<string>( result.Covered ?? [] );
		var sources = new List<ChildSource>( result.Sources ?? [] );
		var prerequisites = new List<PrerequisiteRead>( result.Prerequisites );
		foreach ( var line in lines.Select( x => x.TrimEnd( '\r', '\0' ) ).Where( x => x.Length > 0 ) )
		{
			var f = line.Split( '\t' );
			if ( f is ["source", _, _, _] && uint.TryParse( f[2], System.Globalization.NumberStyles.HexNumber, null, out var declared ) )
			{
				var source = Path.GetFullPath( f[1] );
				sources.Add( new ChildSource( source, declared, Convert.FromHexString( f[3] ) ) );
				prerequisites.Add( new PrerequisiteRead( source, File.Exists( source + "_c" ) ? source + "_c" : null ) );
				continue;
			}

			if ( f is not ["special", _, _, _, _, _] || !uint.TryParse( f[2], out var data ) || !uint.TryParse( f[3], System.Globalization.NumberStyles.HexNumber, null, out var fingerprint ) )
				return result with { Success = false, Log = $"malformed special dependency: {line}\n{result.Log}" };

			special.Add( new SpecialDependency( f[1], data, f[4], fingerprint ) );
			covered.Add( Path.GetFullPath( f[5] ) );
		}

		return result with { Special = special, Covered = covered, Sources = sources, Prerequisites = prerequisites };
	}

	static bool Add<T>( List<T> list, T item )
	{
		list.Add( item );
		return true;
	}

	static uint Hex( string value ) => uint.Parse( value, System.Globalization.NumberStyles.HexNumber );
}
