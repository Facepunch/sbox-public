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
	int CompilerHash => HashCode.Combine( Active, Current == this, Json.SerializeAsObject( Config.GetCompileSettings() ).ToJsonString(), Config.IsStandaloneOnly, Config.Org, Config.Ident, Config.Type );

	/// <summary>
	/// Set by tools that only build runtime code.
	/// </summary>
	internal static bool SkipEditorCompilation { get; set; }

	private void UpdateCompiler()
	{
		// The launcher may save upgraded project metadata, but compilation belongs to the editor it launches.
		if ( Application.IsStandalonePanelBuild ) return;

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
			if ( Config.Type is ("game" or "menu" or "addon" or "mount") && GameCompileMode is { } mode )
				compilerSettings.ReleaseMode = mode;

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

			if ( Application.IsDedicatedServer && Config.Type == "game" )
				Log.Info( $"Compiling local game '{compilerName}' in {compilerSettings.ReleaseMode} mode." );

			Compiler = CompileGroup.CreateCompiler( compilerName, codePath, compilerSettings );
			ConfigureAssemblyCache( Compiler );
			if ( IsRetailGameClient && BundledProjectPath( ConfigFilePath ) is { } bundled )
			{
				Compiler.PrecompiledAssemblyPath = Path.Combine( GetRootPath(), ".bin", $"{Compiler.AssemblyName}.dll" );
				Compiler.AllowPrecompiledFallback = bundled == SandboxProject;
			}

			Compiler.GeneratedCode.AppendLine( $"global using Microsoft.AspNetCore.Components;" );
			Compiler.GeneratedCode.AppendLine( $"global using Microsoft.AspNetCore.Components.Rendering;" );
			Compiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalGameNamespace;" );

			if ( Config.Type == "tool" )
			{
				Compiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalToolsNamespace;" );
				Compiler.AddReference( "Sandbox.Tools" );
				Compiler.AddReference( "Sandbox.Desktop" );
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
			if ( HasAssetsPath() && (Config.Type != "mount" || Application.IsEditor) )
			{
				var assets = GetAssetsPath();
				Compiler.AdditionalFilesProvider = () => SurfaceDescriptions( assets );
			}

			Compiler.WatchForChanges();
		}

		if ( Application.IsEditor )
		{
			// update editor compiler if we're running in the editor

			if ( Config.Type is "game" or "menu" or "addon" or "mount" )
			{
				UpdateEditorCompiler();
			}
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
		ConfigureAssemblyCache( EditorCompiler );

		if ( Compiler is not null )
		{
			// reference the main code assembly		
			EditorCompiler.AddReference( Compiler );
		}

		EditorCompiler.AddToolBaseReference();

		EditorCompiler.AddReference( "Sandbox.Tools" );
		EditorCompiler.AddReference( "Sandbox.Desktop" );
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

		EditorCompiler.AddReference( "package.local.actiongraph" );
		EditorCompiler.AddReference( "package.local.shadergraph" );
		EditorCompiler.AddReference( "package.local.moviemaker" );
		EditorCompiler.AddReference( "package.local.hammer" );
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

				var cll = assembly.GetArchiveBytes();

				project.AssemblyFileSystem.CreateDirectory( "/.bin" );
				project.AssemblyFileSystem.WriteAllBytes( $"/.bin/{assembly.Compiler.AssemblyName}.dll", assembly.AssemblyData );
				project.AssemblyFileSystem.WriteAllBytes( $"/.bin/{assembly.Compiler.AssemblyName}.cll", cll );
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
		// Old menu sources can survive an update. Don't include them in a cache lookup or compile.
		if ( IsRetailGameClient && BundledProjectPath( ConfigFilePath ) == MenuProject )
		{
			const string dll = "package.local.menu.dll";
			var path = Path.Combine( GetRootPath(), ".bin", dll );
			if ( !File.Exists( path ) )
				throw new FileNotFoundException( "Missing retail menu DLL. Verify the installation or run SboxBuild build-addons --seed-only.", path );

			var bytes = File.ReadAllBytes( path );
			AssemblyFileSystem.CreateDirectory( "/.bin" );
			AssemblyFileSystem.WriteAllBytes( $"/.bin/{dll}", bytes );
			Log.Info( $"Loaded shipped {dll}" );
			return true;
		}

		// Only load precompiled .bin assemblies in Retail; Developer builds compile with live hotload.
		if ( !Application.IsRetail || Application.IsEditor || Application.IsUnitTest || Application.IsHeadless || !CanLoadFlatAssemblies( ConfigFilePath, Application.IsStandalone ) )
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
			using var scope = ProfileScope.Open( "Project.CopyFlatAssembly" );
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

	static bool IsRetailGameRuntime => Application.IsRetail && !Application.IsEditor && !Application.IsUnitTest &&
		!Application.IsStandalone && (!Application.IsHeadless || Application.IsDedicatedServer);

	static Compiler.ReleaseMode? GameCompileMode
	{
		get
		{
			if ( Application.IsDedicatedServer )
			{
				var debugCode = Utility.CommandLine.GetSwitch( "-debugcode", null );
				if ( debugCode is "" or "1" )
					return Compiler.ReleaseMode.Debug;

				if ( debugCode is null && Utility.CommandLine.HasSwitch( "-useprojectsettings" ) )
					return null;
			}

			return IsRetailGameRuntime ? Compiler.ReleaseMode.Release : null;
		}
	}

	internal static bool IsRetailGameClient => IsRetailGameRuntime && !Application.IsHeadless;

	internal const string MenuProject = "addons/menu/.sbproj";
	internal const string SandboxProject = "addons/sandbox/sandbox.sbproj";
	internal static readonly IReadOnlyList<string> BundledProjects = [MenuProject, SandboxProject, "addons/benchmark/benchmark.sbproj"];

	internal static void ConfigureAssemblyCache( Compiler compiler )
	{
		if ( Application.IsUnitTest || Application.IsStandalone )
			return;

		// The retail game hides source paths so its builds match the shipped DLLs. The editor and Developer keep absolute paths for debugging.
		if ( Application.IsRetail && !Application.IsEditor )
			compiler.UseAbsoluteSourcePaths = false;

		var local = EngineFileSystem.Root.GetFullPath( AssemblyDiskCache.LocalDirectory );
		compiler.DiskCache = new AssemblyDiskCache( local );
		if ( compiler.Group.IsRuntime ) compiler.TrimBuildMemory = ClosedGameMemory.TrimBuildMemory;
	}

	internal static bool CanLoadFlatAssemblies( string configFile, bool standalone ) => standalone || !IsBundledProjectPath( configFile );

	internal static bool IsBundledProjectPath( string projectPath ) => BundledProjectPath( projectPath ) is not null;

	internal static string BundledProjectPath( string projectPath )
	{
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var config = NormalizeConfigFilePath( projectPath );
		return BundledProjects.FirstOrDefault( path => string.Equals( config, NormalizeConfigFilePath( EngineFileSystem.Root.GetFullPath( path ) ), comparison ) );
	}
}
