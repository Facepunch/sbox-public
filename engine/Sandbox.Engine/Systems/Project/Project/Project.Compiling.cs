using Microsoft.CodeAnalysis;
using System.IO;
using System.Text.Json.Serialization;

namespace Sandbox;

public partial class Project
{

	/// <summary>
	/// Whether the project's code has a compiler assigned.
	/// </summary>
	[JsonIgnore]
	public bool HasCompiler => Compiler is not null || EditorCompiler is not null;

	/// <summary>
	/// The compiler for this project's game code, null when it has none. Internal so game code
	/// can't see it - editor code reaches it through the Sandbox.Tools Project extensions.
	/// </summary>
	[JsonIgnore]
	internal Compiler Compiler { get; private set; }

	/// <summary>
	/// The compiler for this project's editor code, null when it has none. Internal so game code
	/// can't see it - editor code reaches it through the Sandbox.Tools Project extensions.
	/// </summary>
	[JsonIgnore]
	internal Compiler EditorCompiler { get; private set; }

	int lastCompilerHash;

	// anything that means we need to re-create the compiler and recompile should be here
	int CompilerHash => HashCode.Combine( Active, Current == this, Json.SerializeAsObject( Config.GetCompileSettings() ).ToJsonString(), Config.IsStandaloneOnly, Config.Org, Config.Ident, Config.Type, string.Join( ";", PackageReferences().Concat( EditorPackageReferences() ).Select( x => x.FullIdent ) ) );

	/// <summary>
	/// Set by tools that override compile settings (such as ProjectBuild forcing Release mode)
	/// so they neither load nor overwrite the editor's cached assemblies.
	/// </summary>
	internal static bool DisableAssemblyCache { get; set; }

	/// <summary>
	/// Set by tools that only build runtime code.
	/// </summary>
	internal static bool SkipEditorCompilation { get; set; }

	/// <summary>
	/// Whether to save/load compiled assemblies to disk.
	/// </summary>
	bool CacheAssemblies => IsBuiltIn && Application.IsEditor && !Application.IsUnitTest && !DisableAssemblyCache;

	/// <summary>
	/// What a cached assembly was compiled from: this project's compile settings and code files, the code files of
	/// every project the engine ships (built-in ones reference each other), and the engine's managed assemblies this
	/// process loaded. Any difference compiles it again.
	/// </summary>
	string CacheFingerprint( string engineCode )
	{
		var code = Stamps( [GetCodePath(), GetEditorPath()] );
		var inputs = $"{Json.SerializeAsObject( Config.GetCompileSettings() ).ToJsonString()}\n{Sandbox.Engine.Protocol.Api}\n{EngineAssemblies.Value}{engineCode}{code}";
		return Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( inputs ) ) );
	}

	static readonly Lazy<string> EngineAssemblies = new( () => Stamps( [EngineFileSystem.Root.GetFullPath( "bin/managed" )], "*.dll" ) );

	static string EngineCode() => Stamps( new[] { "addons", "editor" }.Select( x => EngineFileSystem.Root.GetFullPath( x ) ).Where( Directory.Exists )
		.SelectMany( Directory.EnumerateDirectories ).SelectMany( x => new[] { Path.Combine( x, "Code" ), Path.Combine( x, "Editor" ) } ) );

	static string Stamps( IEnumerable<string> folders, string pattern = "*" )
	{
		// The enumeration fills in each file's size and time, so nothing is opened or queried again per file
		var stamps = new System.Text.StringBuilder();
		var files = folders.Where( Directory.Exists ).SelectMany( x => new DirectoryInfo( x ).EnumerateFiles( pattern, SearchOption.AllDirectories ) )
			.Where( x => pattern != "*" || x.Name.EndsWith( ".cs", StringComparison.OrdinalIgnoreCase ) || x.Name.EndsWith( ".razor", StringComparison.OrdinalIgnoreCase ) );

		foreach ( var file in files.OrderBy( x => x.FullName, StringComparer.OrdinalIgnoreCase ) )
			stamps.AppendLine( $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" );
		return stamps.ToString();
	}

	/// <summary>
	/// The fingerprint of what the compile in progress reads, taken before it reads anything: whatever changes during
	/// it fails the next startup's check.
	/// </summary>
	string compileFingerprint;

	internal static void TakeCacheFingerprints()
	{
		var projects = All.Where( x => x.CacheAssemblies ).ToList();
		if ( projects.Count == 0 ) return;

		var engineCode = EngineCode();
		foreach ( var project in projects ) project.compileFingerprint = project.CacheFingerprint( engineCode );
	}

	internal static void WriteCacheFile( string path, Action<string> write )
	{
		var tmp = $"{path}.{Environment.ProcessId}.tmp";
		write( tmp );
		File.Move( tmp, path, true );
	}

	private void UpdateCompiler()
	{
		// Use shipped assemblies when present.
		if ( Active && LoadPrecompiled() )
			return;

		// Only update the compiler if the config has changed
		var hash = CompilerHash;
		if ( hash == lastCompilerHash ) return;
		lastCompilerHash = hash;

		Compiler?.Dispose();
		Compiler = null;

		if ( !Active )
			return;

		if ( HasCodePath() )
		{
			var compilerSettings = Config.GetCompileSettings();
			if ( IsRetailGameClient && Config.Type is ("game" or "menu" or "library" or "addon" or "mount") )
				compilerSettings.ReleaseMode = Compiler.ReleaseMode.Release;

			if ( Config.Type == "tool" )
			{
				// Allow unsafe - but only in tools projects
				compilerSettings.Unsafe = true;
				compilerSettings.Whitelist = false;
			}

			//
			// Anything with code can be serverside
			//
			if ( Application.IsDedicatedServer )
			{
				var defines = compilerSettings.GetPreprocessorSymbols();
				if ( !defines.Contains( "SERVER" ) )
				{
					compilerSettings.DefineConstants += ";SERVER";
				}
			}

			if ( Config.Type is "game" or "menu" )
			{
				compilerSettings.IgnoreFolders.Add( "editor" );
				compilerSettings.IgnoreFolders.Add( "unittest" );

				//
				// Override unsafe and whitelist stuff for non-standalone
				// games to make sure nobody does anything fishy
				//
				if ( Config.IsStandaloneOnly )
				{
					compilerSettings.Unsafe = true;
					compilerSettings.Whitelist = false;
				}
			}

			var compilerName = $"{Config.Org}.{Config.Ident}".Trim( '.' );
			var codePath = GetCodePath();

			if ( compilerName == "local.toolbase" ) compilerName = "toolbase";

			Log.Trace( $"Create Compiler `{compilerName}`" );

			Compiler = CompileGroup.CreateCompiler( compilerName, codePath, compilerSettings );
			if ( UseBundledGameCache )
				Compiler.LoadCachedAssembly = LoadCachedGameAssembly;

			Compiler.GeneratedCode.AppendLine( $"global using Microsoft.AspNetCore.Components;" );
			Compiler.GeneratedCode.AppendLine( $"global using Microsoft.AspNetCore.Components.Rendering;" );
			Compiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalGameNamespace;" );

			if ( Config.Type == "tool" )
			{
				Compiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalToolsNamespace;" );
				Compiler.AddReference( "Sandbox.Tools" );
				Compiler.AddReference( "Sandbox.Compiling" );
				Compiler.AddReference( "System.Diagnostics.Process" );
				Compiler.AddReference( "System.Net.WebSockets" );
				Compiler.AddReference( "System.Net.WebSockets.Client" );
				Compiler.AddReference( "Microsoft.Win32.Registry" );
				Compiler.AddReference( "System.Memory" );
				Compiler.AddReference( "Sandbox.Bind" );
				Compiler.AddReference( "Facepunch.ActionGraphs" );
				Compiler.AddReference( "SkiaSharp" );
				Compiler.AddReference( "Microsoft.CodeAnalysis" );
				Compiler.AddReference( "Microsoft.CodeAnalysis.CSharp" );

				if ( compilerName != "toolbase" )
				{
					Compiler.AddToolBaseReference();
					//await Project.WaitFor( "toolbase" );
				}
			}

			Compiler.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"Ident\", {Config.FullIdent.QuoteSafe()} )]" );
			Compiler.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"EngineVersion\", {Engine.Protocol.Api.ToString().QuoteSafe()} )]" );
			Compiler.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"EngineMinorVersion\", {1.ToString().QuoteSafe()} )]" );

			foreach ( var reference in PackageReferences() )
			{
				Compiler.AddReference( reference );
			}

			foreach ( var reference in compilerSettings.DistinctAssemblyReferences )
			{
				Compiler.AddReference( reference );
			}

			//
			// If we have a parent package, set up the reference provider so the
			// compiler can resolve the parent package's types. The addon's own
			// ActivePackage Lookup() will find the parent in the other active packages.
			//
			if ( Config.Type == "addon" )
			{
				var parentPackage = Config.GetMetaOrDefault<string>( "ParentPackage", null );
				if ( !string.IsNullOrWhiteSpace( parentPackage ) && Package.TryParseIdentParts( parentPackage, out var parentParts ) )
				{
					var currentAp = PackageManager.Find( Config.FullIdent );
					if ( currentAp is not null )
					{
						CompileGroup.ReferenceProvider = currentAp;
						Compiler.AddReference( $"package.{parentParts.org}.{parentParts.package}" );
					}
				}
			}

			// A typed class per Slang surface in the project's assets, from its reflection, carried in the archive
			if ( HasAssetsPath() )
			{
				var assets = GetAssetsPath();
				Compiler.AdditionalFilesProvider = () => SurfaceDescriptions( assets );
			}

			Compiler.WatchForChanges();
		}

		if ( Application.IsEditor )
		{
			// update editor compiler if we're running in the editor

			if ( Config.Type is "game" or "menu" or "library" or "addon" or "mount" )
			{
				UpdateEditorCompiler();
			}
		}

		if ( CacheAssemblies )
		{
			// see if we've got cached assemblies from a previous compile
			var fingerprint = CacheFingerprint( EngineCode() );
			foreach ( var compiler in new[] { Compiler, EditorCompiler } )
			{
				if ( compiler is null ) continue;

				LoadCachedAssembly( compiler, fingerprint );

				if ( compiler.BuildSuccess )
					compiler.Group.ClearForRecompile( compiler );
			}
		}
	}

	private bool LoadCachedAssembly( Compiler compiler, string fingerprint )
	{
		try
		{
			string directory = Path.Combine( GetRootPath(), ".sbox", "bin" );
			string binPath = Path.Combine( directory, $"{compiler.AssemblyName}.dll" );
			string fingerprintPath = Path.Combine( directory, $"{compiler.AssemblyName}.fingerprint" );
			if ( !File.Exists( binPath ) || !File.Exists( fingerprintPath ) || File.ReadAllText( fingerprintPath ) != fingerprint )
				return false;

			byte[] bytes = File.ReadAllBytes( binPath );
			if ( bytes is null )
				return false;

			var attrs = AssemblyMetadata.GetCustomAttributes( bytes );
			var metadata = attrs
				.Where( a => a.AttributeFullName == "System.Reflection.AssemblyMetadataAttribute" )
				.Where( a => a.Arguments.Length == 2 )
				.ToDictionary(
					a => (string)a.Arguments[0],
					a => (string)a.Arguments[1]
				);

			//
			// Check Fingerprint
			// Can only be reused if it's from the same project and engine version, otherwise we'll need a full recompile.
			//
			if ( metadata.TryGetValue( "Ident", out var ident ) == false || ident != Config.FullIdent )
				return false;

			if ( metadata.TryGetValue( "EngineVersion", out var ver ) == false || ver != Sandbox.Engine.Protocol.Api.ToString() )
				return false;

			if ( metadata.TryGetValue( "CompileTime", out var timeStr ) == false ||
				!DateTime.TryParse( timeStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out var compileTime ) )
				return false;

			//
			// Finally, check if it's out of date.
			// If any source files have been modified since the assembly was compiled, we can't use it.
			//
			foreach ( var fs in compiler.SourceLocations )
			{
				var files = fs.FindFile( "/", "*.*", true );
				foreach ( var file in files )
				{
					string ext = Path.GetExtension( file );
					if ( ext != ".cs" && ext != ".razor" )
						continue; // only care about source files

					string path = fs.GetFullPath( file );
					if ( File.GetLastWriteTimeUtc( path ) > compileTime )
					{
						Log.Info( $"{compiler.Name}: Source file {file} was modified after the cached assembly was compiled. Forcing recompile." );
						return false;
					}

					if ( File.GetCreationTimeUtc( path ) > compileTime )
					{
						Log.Info( $"{compiler.Name}: Source file {file} was added after the cached assembly was compiled. Forcing recompile." );
						return false;
					}
				}
			}

			AssemblyFileSystem.CreateDirectory( "/.bin" );

			// All good, swap in the assembly
			compiler.UpdateFromAssembly( bytes );
			AssemblyFileSystem.WriteAllBytes( $"/.bin/{compiler.AssemblyName}.dll", bytes );

			return true;
		}
		catch
		{
			return false;
		}
	}

	IEnumerable<Package> PackageReferences()
	{
		if ( Config.Type is "game" or "addon" or "mount" )
		{
			foreach ( var library in Project.Libraries.Where( x => x.HasCodePath() ) )
			{
				yield return library.Package;
			}
		}
	}

	/// <summary>
	/// Libraries whose editor code the editor compiler references.
	/// </summary>
	IEnumerable<Package> EditorPackageReferences()
	{
		if ( Config.Type is "game" or "addon" or "mount" )
		{
			foreach ( var library in Project.Libraries.Where( x => x.HasEditorPath() ) )
			{
				yield return library.Package;
			}
		}
	}

	/// <summary>
	/// Initializes the editor compiler if an Editor directory now exists on disk.
	/// </summary>
	internal void RefreshEditorCompiler()
	{
		if ( !Application.IsEditor || !Active || SkipEditorCompilation )
			return;

		if ( Config.Type is not ("game" or "menu" or "library" or "addon" or "mount") )
			return;

		if ( HasEditorPath() && EditorCompiler is null )
		{
			UpdateEditorCompiler();
		}
	}

	/// <summary>
	/// If required, create the editor compiler
	/// </summary>
	void UpdateEditorCompiler()
	{
		EditorCompiler?.Dispose();
		EditorCompiler = null;

		if ( !Active || SkipEditorCompilation )
			return;

		// Current isn't assigned during startup yet. Only compile menu editor code when that project is open.
		if ( Config.Type == "menu" )
		{
			var path = Sandbox.Utility.CommandLine.GetSwitch( "-project", "" ).TrimQuoted();
			if ( !string.Equals( NormalizeConfigFilePath( path ), ConfigFilePath, StringComparison.OrdinalIgnoreCase ) )
				return;
		}

		if ( !HasEditorPath() )
			return;

		var compilerSettings = Config.GetCompileSettings();
		var compilerName = $"{Config.Org}.{Config.Ident}".Trim( '.' ) + ".editor";

		compilerSettings.Unsafe = true;
		compilerSettings.Whitelist = false;

		Log.Trace( $"Create Editor Compiler `{compilerName}`" );

		EditorCompiler = CompileGroup.CreateCompiler( compilerName, GetEditorPath(), compilerSettings );

		if ( Compiler is not null )
		{
			// reference the main code assembly		
			EditorCompiler.AddReference( Compiler );
		}

		EditorCompiler.AddToolBaseReference();

		EditorCompiler.AddReference( "Sandbox.Tools" );
		EditorCompiler.AddReference( "Sandbox.Compiling" );
		EditorCompiler.AddReference( "System.Diagnostics.Process" );
		EditorCompiler.AddReference( "System.Net.WebSockets" );
		EditorCompiler.AddReference( "System.Net.WebSockets.Client" );
		EditorCompiler.AddReference( "Microsoft.Win32.Registry" );
		EditorCompiler.AddReference( "System.Memory" );
		EditorCompiler.AddReference( "Sandbox.Bind" );
		EditorCompiler.AddReference( "Facepunch.ActionGraphs" );
		EditorCompiler.AddReference( "SkiaSharp" );
		EditorCompiler.AddReference( "Microsoft.CodeAnalysis" );
		EditorCompiler.AddReference( "Microsoft.CodeAnalysis.CSharp" );

		EditorCompiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalToolsNamespace;" );
		EditorCompiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalGameNamespace;" );

		foreach ( var reference in PackageReferences() )
		{
			EditorCompiler.AddReference( reference );
		}

		foreach ( var reference in EditorPackageReferences() )
		{
			EditorCompiler.AddEditorReference( reference );
		}

		EditorCompiler.AddReference( "package.local.actiongraph" );
		EditorCompiler.AddReference( "package.local.shadergraph" );
		EditorCompiler.AddReference( "package.local.moviemaker" );
		EditorCompiler.AddReference( "package.local.hammer" );
		EditorCompiler.AddReference( "package.local.dooeditor" );
		EditorCompiler.AddReference( "package.local.animgraph" );

		foreach ( var reference in compilerSettings.DistinctAssemblyReferences )
		{
			EditorCompiler.AddReference( reference );
		}

		EditorCompiler.WatchForChanges();
	}

	internal static async Task<bool> CompileAsync()
	{
		while ( CompileGroup.IsBuilding )
		{
			await Task.Delay( 50 );
		}

		CompileGroup.AllowFastHotload = HotloadManager.hotload_fast;

		return await CompileGroup.BuildAsync();
	}

	internal static IEnumerable<Microsoft.CodeAnalysis.Diagnostic> GetCompileDiagnostics()
	{
		if ( CompileGroup?.BuildResult.Diagnostics is null )
			return Array.Empty<Microsoft.CodeAnalysis.Diagnostic>();

		return CompileGroup.BuildResult.Diagnostics;
	}

	private static void OnCompileSuccess()
	{
		var grouped = CompileGroup.BuildResult.Output.GroupBy( x => Project.FindByCompiler( x.Compiler ) );

		foreach ( var grouping in grouped )
		{
			var project = grouping.Key;
			if ( project is null ) continue;

			foreach ( var assembly in grouping )
			{
				if ( !assembly.Successful )
				{
					continue;
				}

				var cll = assembly.Archive.Serialize();

				project.AssemblyFileSystem.CreateDirectory( "/.bin" );
				project.AssemblyFileSystem.WriteAllBytes( $"/.bin/{assembly.Compiler.AssemblyName}.dll", assembly.AssemblyData );
				project.AssemblyFileSystem.WriteAllBytes( $"/.bin/{assembly.Compiler.AssemblyName}.cll", cll );

				if ( project.CacheAssemblies )
				{
					try
					{
						string binPath = Path.Combine( project.GetRootPath(), ".sbox", "bin" );
						Directory.CreateDirectory( binPath );

						var fingerprint = Path.Combine( binPath, $"{assembly.Compiler.AssemblyName}.fingerprint" );
						File.Delete( fingerprint );
						WriteCacheFile( Path.Combine( binPath, $"{assembly.Compiler.AssemblyName}.dll" ), x => File.WriteAllBytes( x, assembly.AssemblyData ) );
						WriteCacheFile( Path.Combine( binPath, $"{assembly.Compiler.AssemblyName}.cll" ), x => File.WriteAllBytes( x, cll ) );
						if ( project.compileFingerprint is not null ) WriteCacheFile( fingerprint, x => File.WriteAllText( x, project.compileFingerprint ) );
					}
					catch ( Exception ex )
					{
						Log.Warning( $"Failed to write cached assembly for project {project.Config.FullIdent}: {ex.Message}" );
					}
				}
			}
		}
	}

	/// <summary>
	/// Find a project from a compiler
	/// </summary>
	private static Project FindByCompiler( Compiler compiler )
	{
		return Project.All.FirstOrDefault( x => x.Compiler == compiler || x.EditorCompiler == compiler );
	}

	/// <summary>
	/// Loads the project's shipped code in the retail game client.
	/// </summary>
	private bool LoadPrecompiled()
	{
		// Only load precompiled .bin assemblies in Retail; Developer builds compile with live hotload.
		if ( !Application.IsRetail || Application.IsEditor || Application.IsUnitTest || Application.IsHeadless || UseBundledGameCache )
			return false;

		var assemblyPath = Path.Combine( GetRootPath(), ".bin" );
		if ( !Directory.Exists( assemblyPath ) )
		{
			return false;
		}

		var assemblies = Directory.EnumerateFiles( assemblyPath, "*.dll" );
		if ( !assemblies.Any() )
		{
			return false;
		}

		AssemblyFileSystem.CreateDirectory( "/.bin" );
		foreach ( var assembly in assemblies )
		{
			AssemblyFileSystem.WriteAllBytes( $"/.bin/{Path.GetFileName( assembly )}", File.ReadAllBytes( assembly ) );
		}

		return true;
	}

	/// <summary>
	/// The project's Slang surfaces described for their typed classes (<see cref="Borealis.Backend.OfflineShaders.DescribeGameSurfaces"/>),
	/// as the code archive carries them: <c>surfaces/shaders/rock.surface</c> for <c>shaders/rock.shader</c>.
	/// </summary>
	static IEnumerable<CodeArchive.AdditionalFile> SurfaceDescriptions( string assets )
	{
		var game = System.IO.Path.GetFullPath( EngineFileSystem.Root.GetFullPath( "/" ) );
		return Borealis.Backend.OfflineShaders.DescribeGameSurfaces( game, assets )
			.Select( d => new CodeArchive.AdditionalFile( d.Description, "surfaces/" + System.IO.Path.ChangeExtension( d.Path, Generator.SurfaceClassWriter.Extension ) ) );
	}

	static bool IsRetailGameClient => Application.IsRetail && !Application.IsEditor && !Application.IsUnitTest &&
		!Application.IsHeadless && !Application.IsStandalone;

	bool UseBundledGameCache => IsRetailGameClient && IsBundledGame();

	internal bool IsBundledGame()
	{
		if ( Config.Type != "game" || Config.Org != "facepunch" || Config.Ident is not ("sandbox" or "benchmark") )
			return false;

		var path = EngineFileSystem.Root.GetFullPath( $"addons/{Config.Ident}/{Config.Ident}.sbproj" );
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		return string.Equals( ConfigFilePath, NormalizeConfigFilePath( path ), comparison );
	}

	internal async Task<string> GetBuiltGameAssemblyCachePathAsync( string binPath, byte[] archive )
	{
		var references = await Compiler.BuildReferencesAsync( Compiler.Output.Archive );
		return GetGameAssemblyCachePath( binPath, archive, references );
	}

	static string GetGameAssemblyCachePath( string binPath, byte[] archive, IReadOnlyList<PortableExecutableReference> references )
	{
		var toolchain = new[]
		{
			typeof( Project ).Module.ModuleVersionId,
			typeof( Compiler ).Module.ModuleVersionId,
			typeof( Sandbox.Generator.Processor ).Module.ModuleVersionId,
			typeof( Sandbox.Razor.RazorProcessor ).Module.ModuleVersionId,
			typeof( Microsoft.CodeAnalysis.Compilation ).Module.ModuleVersionId,
			typeof( Microsoft.CodeAnalysis.CSharp.CSharpCompilation ).Module.ModuleVersionId
		};
		var modules = references.SelectMany( x => ((Microsoft.CodeAnalysis.AssemblyMetadata)x.GetMetadata()).GetModules() );
		var versions = toolchain.Concat( modules.Select( x => x.GetModuleVersionId() ) ).Order();
		var compilerKey = Sandbox.Utility.Crc64.FromString( string.Join( '|', versions ) );
		var crc = Sandbox.Utility.Crc64.FromBytes( archive );
		return Path.Combine( binPath, $"{compilerKey:x16}-{crc:x16}" );
	}

	byte[] LoadCachedGameAssembly( CodeArchive archive, IReadOnlyList<PortableExecutableReference> references )
	{
		var binPath = Path.Combine( GetRootPath(), ".bin" );
		if ( !Directory.Exists( binPath ) )
			return null;

		var bytes = archive.Serialize();
		var directory = GetGameAssemblyCachePath( binPath, bytes, references );
		var assemblyPath = Path.Combine( directory, $"package.{archive.CompilerName}.dll" );
		var archivePath = Path.ChangeExtension( assemblyPath, ".cll" );
		if ( !File.Exists( assemblyPath ) || !File.Exists( archivePath ) )
			return null;

		try
		{
			return bytes.AsSpan().SequenceEqual( File.ReadAllBytes( archivePath ) )
				? File.ReadAllBytes( assemblyPath )
				: null;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Trace( $"Could not read the cached assembly for {Config.FullIdent}: {e.Message}" );
			return null;
		}
	}
}
