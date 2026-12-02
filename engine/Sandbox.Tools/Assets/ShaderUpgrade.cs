using Sandbox.ShaderCompiler;
using System;
using System.IO;

namespace Editor;

/// <summary>
/// Upgrading a VFX <c>.shader</c> to Slang, as the editor's upgrade prompt and the asset browser's "Upgrade to Slang" do it
/// (shader spec 3.6). The shader becomes a standalone module through <see cref="PassConverter"/>, the converter that draws
/// VFX shaders at run time: its code as it is, its modes declared, a geometry or tessellation stage dropped with a
/// <c>// compat:</c> note (<see cref="PassConverter.Notes"/>). Slang shaders are <c>.shader</c> files too, so the module takes
/// the shader's place (its materials draw it under the same name) and the VFX source is kept beside it as
/// <c>name.shader.legacy</c>, which nothing compiles: renaming it back undoes the upgrade. The module is compiled; when it
/// doesn't compile the VFX source goes back in its place and nothing else is left behind.
/// </summary>
public static partial class ShaderUpgrade
{
	/// <summary>What became of a shader.</summary>
	public enum UpgradeKind
	{
		/// <summary>Upgraded, and the module compiles.</summary>
		Upgraded,
		/// <summary>Upgraded, and the module compiles, but the conversion left something out or stubbed it: <see cref="UpgradeResult.Notes"/>.</summary>
		UpgradedWithNotes,
		/// <summary>Not upgraded: not a VFX shader, a kept source from an earlier upgrade is there, it can't be converted, or the module doesn't compile. The <c>.shader</c> is as it was.</summary>
		Failed,
	}

	/// <summary>
	/// An upgrade: what it made and where, what the conversion left out or stubbed (its <c>// compat:</c> notes), the compile
	/// error (null when it compiled) and a one-line reason or outcome for the editor to show.
	/// </summary>
	public sealed record UpgradeResult( UpgradeKind Kind, string Path, IReadOnlyList<string> Notes, string Errors, string Message )
	{
		/// <summary>
		/// The conversion's report for an upgrade that compiled, as the device and the shader corpus give theirs: the includes
		/// it reads and where they were found, what was dropped, and the combinations compiled to check it. Null otherwise.
		/// </summary>
		public ConversionReport Report { get; init; }
	}

	/// <summary>Where an upgrade keeps the VFX source it replaced: <c>name.shader.legacy</c>, which nothing compiles.</summary>
	public static string LegacyPath( string shaderPath ) => shaderPath + ".legacy";

	/// <summary>Whether a shader's text is VFX's (the legacy format): top-level <c>HEADER</c>, <c>MODES</c>, <c>VS</c>, <c>PS</c>, ... blocks (<see cref="ShaderFormat.IsVfxSource"/>).</summary>
	public static bool IsLegacySource( string text ) => ShaderFormat.IsVfxSource( text );

	/// <summary>Whether the file is a VFX <c>.shader</c> (by its content, not its name: <see cref="ShaderFormat.Classify"/>); false when it can't be read.</summary>
	public static bool IsLegacy( string path ) => ShaderFormat.Classify( path ) == ShaderFileKind.Vfx;

	/// <summary>Folders of a project that aren't its own shaders: installed libraries (packages), build output, and dot folders (<c>.sbox</c>'s cloud and transient files).</summary>
	static readonly HashSet<string> SkippedFolders = new( StringComparer.OrdinalIgnoreCase ) { "Libraries", "bin", "obj", "node_modules" };

	/// <summary>
	/// The project's own VFX <c>.shader</c> files under <paramref name="projectRoot"/>, sorted by path: not those of installed
	/// libraries (<c>Libraries</c>), cloud packages (<c>.sbox</c>) or any other dot or build folder.
	/// </summary>
	public static IReadOnlyList<string> FindLegacy( string projectRoot )
	{
		var found = new List<string>();
		if ( string.IsNullOrEmpty( projectRoot ) || !Directory.Exists( projectRoot ) ) return found;

		var folders = new Stack<string>();
		folders.Push( projectRoot );
		while ( folders.Count > 0 )
		{
			var folder = folders.Pop();
			try
			{
				foreach ( var sub in Directory.EnumerateDirectories( folder ) )
				{
					var name = Path.GetFileName( sub );
					if ( name.StartsWith( '.' ) || SkippedFolders.Contains( name ) ) continue;
					folders.Push( sub );
				}

				found.AddRange( Directory.EnumerateFiles( folder, "*.shader" ).Where( IsLegacy ) );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				// A folder that can't be read has no shaders to upgrade
			}
		}

		found.Sort( StringComparer.OrdinalIgnoreCase );
		return found;
	}

	static readonly HashSet<string> warned = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// What the editor logs when it compiles a VFX <c>.shader</c> of a project: once a session per shader.
	/// </summary>
	public static string LegacyWarning( string name ) => $"{name}: legacy shader format (VFX). It's still supported for the legacy window, 12 months after the release that makes Slang the .shader format. Upgrade it from the prompt the editor shows when the project opens, or right-click it in the asset browser and choose Upgrade to Slang.";

	/// <summary>Warn, once a session, that the shader being compiled is a VFX <c>.shader</c>.</summary>
	internal static void WarnIfLegacy( string absolutePath, string name )
	{
		if ( !IsLegacy( absolutePath ) ) return;
		lock ( warned )
		{
			if ( !warned.Add( absolutePath ) ) return;
		}

		Log.Warning( LegacyWarning( name ) );
	}

	/// <summary>
	/// Upgrade the <c>.shader</c> at <paramref name="shaderPath"/>: convert it (<see cref="PassConverter.ConvertStandalone"/>),
	/// keep its VFX source as <c>name.shader.legacy</c> (<see cref="LegacyPath"/>), write the module in its place and compile
	/// it. When it doesn't compile, the VFX source (and any earlier kept source) goes back as it was. A kept source from an
	/// earlier upgrade is there to undo that one, so it's only replaced when <paramref name="overwrite"/>.
	/// <paramref name="compile"/> compiles the module at a path, giving its errors or null; <see cref="CompileModule(string)"/>
	/// when it isn't given.
	/// </summary>
	public static async Task<UpgradeResult> UpgradeAsync( string shaderPath, bool overwrite = false, Func<string, string> compile = null )
	{
		var file = Path.GetFileName( shaderPath );
		string text;
		try
		{
			text = await File.ReadAllTextAsync( shaderPath );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return Failed( $"can't be read: {e.Message}" );
		}

		if ( !IsLegacySource( text ) )
			return Failed( "isn't a VFX shader: it has no HEADER, MODES, VS or PS blocks" );

		var legacy = LegacyPath( shaderPath );
		var earlier = File.Exists( legacy ) ? await File.ReadAllTextAsync( legacy ) : null;
		if ( earlier is not null && !overwrite )
			return Failed( $"{Path.GetFileName( legacy )} is there already, from an earlier upgrade: upgrading again would replace it" );

		if ( PassConverter.Refuse( text ) is { } refusal )
			return Failed( $"can't be converted: {refusal}" );

		var name = Path.GetFileNameWithoutExtension( shaderPath );
		string module;
		try
		{
			module = PassConverter.ConvertStandalone( text, name );
		}
		catch ( FormatException e )
		{
			return Failed( $"can't be converted: {e.Message}" );
		}

		var notes = PassConverter.Notes( module ).ToList();
		var lineEnding = text.Contains( "\r\n", StringComparison.Ordinal ) ? "\r\n" : "\n";

		// The VFX source, kept where nothing compiles it, before the Slang takes its place
		await File.WriteAllTextAsync( legacy, text );
		await File.WriteAllTextAsync( shaderPath, module.Replace( "\r\n", "\n" ).Replace( "\n", lineEnding ) );

		string errors;
		var checkedSets = new List<(StageKind Stage, IReadOnlyDictionary<string, int> Values)>();
		var uncheckedPairs = new List<string>();
		try
		{
			errors = compile is not null ? compile( shaderPath ) : await Task.Run( () => CompileModule( shaderPath, SearchFolders( shaderPath ), checkedSets, uncheckedPairs ) );
		}
		catch ( Exception e )
		{
			errors = e.Message;
		}

		if ( errors is not null )
		{
			// Put it all back: the VFX shader keeps drawing as it did
			await File.WriteAllTextAsync( shaderPath, text );
			if ( earlier is not null ) await File.WriteAllTextAsync( legacy, earlier );
			else File.Delete( legacy );
			return new UpgradeResult( UpgradeKind.Failed, shaderPath, notes, errors, $"the Slang doesn't compile, so the VFX shader is as it was: {FirstLine( errors )}" );
		}

		var kept = $"original kept as {Path.GetFileName( legacy )}";
		var report = ConversionReport.Of( file, ConversionSource.Vfx, module, SearchFolders( shaderPath ) ) with { Checked = checkedSets };
		var tried = checkedSets.Count > 0 ? $" ({checkedSets.Count} combination{(checkedSets.Count == 1 ? "" : "s")} checked{(uncheckedPairs.Count > 0 ? $"; {uncheckedPairs.Count} pair{(uncheckedPairs.Count == 1 ? "" : "s")} the rules may allow not checked: {string.Join( ", ", uncheckedPairs.Take( 3 ) )}" : "")})" : "";
		return notes.Count == 0
			? new UpgradeResult( UpgradeKind.Upgraded, shaderPath, notes, null, $"upgraded and compiles{tried}; {kept}" ) { Report = report }
			: new UpgradeResult( UpgradeKind.UpgradedWithNotes, shaderPath, notes, null, $"upgraded and compiles{tried}, {notes.Count} note{(notes.Count == 1 ? "" : "s")}: {string.Join( "; ", notes )}; {kept}" ) { Report = report };

		UpgradeResult Failed( string reason ) => new( UpgradeKind.Failed, null, [], null, $"{file} {reason}" );
	}

	/// <summary>Whether the project said not to ask about its VFX shaders again (a project cookie).</summary>
	public static bool DontAsk
	{
		get => ProjectCookie?.Get( "shaderupgrade.dontask", false ) ?? false;
		set => ProjectCookie?.Set( "shaderupgrade.dontask", value );
	}

	/// <summary>
	/// When the project at <paramref name="projectRoot"/> has VFX shaders of its own and hasn't said not to ask, show the
	/// upgrade prompt listing them (<see cref="ShaderUpgradeWindow"/>). Called once the editor is open.
	/// </summary>
	internal static void PromptForProject( string projectRoot )
	{
		if ( DontAsk ) return;

		var shaders = FindLegacy( projectRoot );
		if ( shaders.Count == 0 ) return;

		Log.Info( $"{shaders.Count} VFX shader{(shaders.Count == 1 ? "" : "s")} in the project: asking to upgrade them" );
		ShaderUpgradeWindow.Open( shaders, projectRoot, prompt: true );
	}

	/// <summary>The shader's own folder, then the engine's core shaders.</summary>
	static List<string> SearchFolders( string shaderPath )
	{
		var folders = new List<string> { Path.GetDirectoryName( Path.GetFullPath( shaderPath ) ) };
		if ( EngineFileSystem.Root?.GetFullPath( "/core/shaders" ) is { } core && Directory.Exists( core ) ) folders.Add( core );
		return folders;
	}

	static SlangCompiler Compiler( List<string> folders )
	{
		var game = EngineFileSystem.Root?.GetFullPath( "/" ) ?? throw new InvalidOperationException( "The engine's file system isn't up" );
		// The native folder Slang is in, as Borealis.Backend's EngineFolders names it
		var native = OperatingSystem.IsWindows() ? "win64" : OperatingSystem.IsMacOS() ? "osxarm64" : "linuxsteamrt64";
		return new SlangCompiler( Path.Combine( game, "bin", native ), folders );
	}

	/// <summary>The surface compiled with every pass; the first error, or null.</summary>
	public static async Task<string> CompileSurfaceAsync( string path ) => await CompileSurfaceAsync( path, SearchFolders( path ) );

	static async Task<string> CompileSurfaceAsync( string path, List<string> folders )
	{
		try
		{
			await Compiler( folders ).CompileSurfaceAsync( path );
			return null;
		}
		catch ( Sandbox.ShaderCompiler.ShaderCompileException e )
		{
			return e.Errors;
		}
	}

	/// <summary>
	/// The module's stages, each compiled with the combinations <see cref="PassCombinations.ToCheck(PassModule, StageKind, int, Action{string})"/>
	/// gives (all of a few; else every pair of combos at every pair of values, so features that break only together are
	/// found); the first error, after the stage and combination it's from, or null.
	/// </summary>
	public static string CompileModule( string path ) => CompileModule( path, SearchFolders( path ), null );

	/// <summary>The most combinations an upgrade check has queued at once.</summary>
	static int MaxCompilesAtOnce => Math.Clamp( Environment.ProcessorCount / 2, 2, 8 );

	static string CompileModule( string path, List<string> folders, List<(StageKind Stage, IReadOnlyDictionary<string, int> Values)> checkedSets, List<string> uncheckedPairs = null )
	{
		try
		{
			var compiler = Compiler( folders );
			var module = PassModule.Read( path, folders );
			var all = new List<(StageKind Stage, Dictionary<string, int> Values)>();
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				foreach ( var values in PassCombinations.ToCheck( module, stage, unchecked_: pair => uncheckedPairs?.Add( $"{stage} {pair}" ) ) ) all.Add( (stage, values) );
			}

			// A few at a time, at background priority so the editor's own compiles go first; none more once one fails, so a
			// broken shader rolls back after its first batch
			string first = null;
			foreach ( var batch in all.Chunk( MaxCompilesAtOnce ) )
			{
				var compiles = batch.Select( c => (c.Stage, c.Values, Task: compiler.CompilePassAsync( module, c.Stage, c.Values, CompilePriority.Background() )) ).ToList();
				foreach ( var (stage, values, task) in compiles )
				{
					checkedSets?.Add( (stage, values) );
					try
					{
						task.GetAwaiter().GetResult();
					}
					catch ( Sandbox.ShaderCompiler.ShaderCompileException e )
					{
						first ??= $"{stage} stage{(values.Count == 0 ? "" : $" with {string.Join( ' ', values.Select( v => $"{v.Key}={v.Value}" ) )}")}: {e.Errors}";
					}
				}

				if ( first is not null ) break;
			}

			return first;
		}
		catch ( Sandbox.ShaderCompiler.ShaderCompileException e )
		{
			return e.Errors;
		}
		catch ( Exception e ) when ( e is FormatException or InvalidOperationException or IOException )
		{
			return e.Message;
		}
	}

	/// <summary>A compile error's gist: its first line, and the line naming what it's about (Slang puts that under the source line).</summary>
	public static string FirstLine( string text )
	{
		var lines = text?.Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) ?? [];
		if ( lines.Length == 0 ) return "";
		var marked = lines.Skip( 1 ).FirstOrDefault( l => l.Contains( '^' ) );
		var detail = marked?[(marked.LastIndexOf( '^' ) + 1)..].TrimStart( '~', ' ' ).Trim();
		if ( string.IsNullOrEmpty( detail ) || lines[0].Contains( detail, StringComparison.Ordinal ) ) return lines[0];

		// Slang's caret line repeats the error's kind ("undefined identifier") before what it names: say it once
		var colon = lines[0].LastIndexOf( ": ", StringComparison.Ordinal );
		var kind = colon < 0 ? null : lines[0][(colon + 2)..].Trim();
		return !string.IsNullOrEmpty( kind ) && detail.StartsWith( kind, StringComparison.Ordinal ) ? $"{lines[0][..colon]}: {detail}" : $"{lines[0]}: {detail}";
	}
}
