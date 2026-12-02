using Sandbox.ContentBuild;
using System;
using System.IO;

namespace Editor;

/// <summary>
/// What the editor is compiling, for <see cref="AssetCompileStatus"/> and <see cref="AssetCompilesWindow"/>: the assets and
/// shaders compiling now, those that failed or were blocked and haven't built since, and the last ones that compiled.
/// <see cref="EditorContentBuild"/> and <see cref="ShaderCompiles"/> report here.
/// </summary>
internal static class AssetCompiles
{
	public enum Status { Compiling, Failed, Blocked, Compiled }

	/// <param name="Path">Absolute path of the source.</param>
	/// <param name="Status">Compiling, failed, blocked because something it reads failed, or compiled.</param>
	/// <param name="Time">When it got to its status.</param>
	/// <param name="Duration">How long its compile took, once it's done.</param>
	/// <param name="Error">Why it failed or was blocked: what went wrong, then what its compiler logged.</param>
	/// <param name="Problems">Where its errors are, from compilers that say.</param>
	/// <param name="Shader">Compiled by <see cref="ShaderCompiles"/>, not the content build.</param>
	public sealed record Entry( string Path, Status Status, DateTime Time, TimeSpan? Duration = null, string Error = null, IReadOnlyList<Problem> Problems = null, bool Shader = false );

	/// <param name="File">The file the error is in, as its compiler names it.</param>
	/// <param name="Line">The line it's on, or 0 if that isn't known.</param>
	/// <param name="Message">What went wrong.</param>
	public sealed record Problem( string File, int Line, string Message );

	/// <summary>
	/// The most it keeps that compiled, the latest
	/// </summary>
	const int MaxCompiled = 100;

	static readonly Dictionary<string, Entry> entries = new( StringComparer.OrdinalIgnoreCase );
	static (int Finished, int Total)? contentProgress, shaderProgress;

	public static IReadOnlyCollection<Entry> All => entries.Values;

	/// <summary>
	/// Goes up each time <see cref="All"/> changes.
	/// </summary>
	public static int Version { get; private set; }

	public static int Failed => entries.Values.Count( x => x.Status is Status.Failed or Status.Blocked );

	/// <summary>
	/// How many compiles have finished of those known, while any run: the content build's after startup (startup's show on
	/// the splash screen), and the shaders'.
	/// </summary>
	public static (int Finished, int Total)? Progress => contentProgress is null && shaderProgress is null ? null
		: ((contentProgress?.Finished ?? 0) + (shaderProgress?.Finished ?? 0), (contentProgress?.Total ?? 0) + (shaderProgress?.Total ?? 0));

	/// <summary>
	/// When the compiles running now began, or the last ones that ran.
	/// </summary>
	public static DateTime CompilingSince { get; private set; }

	/// <summary>
	/// A compile of a content build after startup started or finished.
	/// </summary>
	public static void Track( BuildProgress progress, List<ContentRoot> roots )
	{
		if ( Progress is null ) CompilingSince = DateTime.Now;
		contentProgress = (progress.Finished, progress.Total);

		foreach ( var name in progress.Running ) Started( SourcePath( roots, name ) );
		if ( progress.Compiled is { } compiled ) Finished( SourcePath( roots, compiled ), progress.Error );
	}

	/// <summary>
	/// A content build finished: what it couldn't build is what fails now. One that failed before and isn't reported
	/// again was fixed without a compile, or is gone, as is one that compiled and has since been deleted.
	/// </summary>
	public static void Settle( BuildReport report, List<ContentRoot> roots )
	{
		foreach ( var entry in entries.Values.Where( x => !x.Shader && (x.Status is Status.Failed or Status.Blocked || !File.Exists( x.Path )) ).ToList() )
			entries.Remove( entry.Path );

		foreach ( var name in report.Failed ) Set( new( SourcePath( roots, name ), Status.Failed, DateTime.Now, Error: report.Errors.GetValueOrDefault( name, "" ) ) );
		foreach ( var name in report.Blocked ) Set( new( SourcePath( roots, name ), Status.Blocked, DateTime.Now, Error: report.Errors.GetValueOrDefault( name, "" ) ) );
	}

	/// <summary>
	/// A content build ended, finished or not. Compiles it left running start again with the next one.
	/// </summary>
	public static void Ended()
	{
		contentProgress = null;
		Forget( x => !x.Shader && x.Status == Status.Compiling );
	}

	/// <summary>
	/// Shaders compiling one after another: how many have finished of those queued, or null once they're done.
	/// </summary>
	public static void ShadersQueued( (int Finished, int Total)? progress )
	{
		if ( progress is not null && Progress is null ) CompilingSince = DateTime.Now;
		shaderProgress = progress;
		if ( progress is null ) Forget( x => x.Shader && x.Status == Status.Compiling );
		else Version++;
	}

	public static void Started( string path, bool shader = false )
	{
		path = Normalize( path );
		if ( entries.GetValueOrDefault( path )?.Status != Status.Compiling ) Set( new( path, Status.Compiling, DateTime.Now, Shader: shader ) );
	}

	/// <summary>
	/// A compile finished: <paramref name="error"/> is why it failed, then what its compiler logged, or null if it compiled.
	/// </summary>
	public static void Finished( string path, string error, IReadOnlyList<Problem> problems = null, bool shader = false )
	{
		path = Normalize( path );
		var started = entries.GetValueOrDefault( path ) is { Status: Status.Compiling } compiling ? compiling.Time : (DateTime?)null;
		Set( new( path, error is null ? Status.Compiled : Status.Failed, DateTime.Now, DateTime.Now - started, error, problems, shader ) );
	}

	/// <summary>
	/// One spelling of a path, whoever reports it: startup names shaders with forward slashes and the shader queue with
	/// backslashes, and an entry is found by its path.
	/// </summary>
	static string Normalize( string path ) => Path.IsPathRooted( path ) ? Path.GetFullPath( path ) : path;

	/// <summary>
	/// Takes the ones that compiled off the list.
	/// </summary>
	public static void ClearCompiled() => Forget( x => x.Status == Status.Compiled );

	public static void Forget( Func<Entry, bool> which )
	{
		foreach ( var entry in entries.Values.Where( which ).ToList() ) entries.Remove( entry.Path );
		Version++;
	}

	static void Set( Entry entry )
	{
		entries[entry.Path] = entry;

		var compiled = entries.Values.Where( x => x.Status == Status.Compiled ).OrderBy( x => x.Time ).ToList();
		foreach ( var old in compiled.Take( compiled.Count - MaxCompiled ) ) entries.Remove( old.Path );

		Version++;
	}

	/// <summary>
	/// Where a source a build names is: its root-relative path, after its root's mod when the build has several roots.
	/// </summary>
	static string SourcePath( List<ContentRoot> roots, string name )
	{
		if ( roots.Count == 1 ) return Path.GetFullPath( Path.Combine( roots[0].Path, name ) );

		var colon = name.IndexOf( ':' );
		var root = colon > 0 ? roots.FirstOrDefault( x => string.Equals( x.Mod, name[..colon], StringComparison.OrdinalIgnoreCase ) ) : null;
		return root is null ? name : Path.GetFullPath( Path.Combine( root.Path, name[(colon + 1)..] ) );
	}
}
