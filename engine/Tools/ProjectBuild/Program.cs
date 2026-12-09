using Sandbox;
using Sandbox.Tasks;
using System;
using System.IO;
using System.Linq;

namespace Facepunch.ProjectBuild;

class Program
{
	/// <summary>
	/// Builds a project for distribution or seeds the shipped assembly cache.
	/// </summary>
	[STAThread]
	public static int Main( string[] args )
	{
		var projectPath = GetArgument( args, "--project" ) ?? "addons/menu/.sbproj";
		var outputPath = GetArgument( args, "--out" );

		if ( !string.IsNullOrEmpty( outputPath ) )
		{
			outputPath = Path.GetFullPath( outputPath );
		}

		var seed = Array.IndexOf( args, "--seed-cache" ) >= 0;
		Project.SkipEditorCompilation = seed || Array.IndexOf( args, "--runtime-only" ) >= 0;
		if ( seed && outputPath is null )
		{
			Console.Error.WriteLine( "ProjectBuild: supply --out for a seed or run SboxBuild build-addons --seed-only to publish the bundled cache." );
			return 1;
		}

		using var appSystem = new ToolAppSystem();
		if ( !Application.IsEditor )
			throw new InvalidOperationException( "ProjectBuild requires tool mode so every dependency compiles from source." );

		projectPath = Path.GetFullPath( projectPath );
		if ( outputPath is null && Project.IsBundledProjectPath( projectPath ) )
		{
			Console.Error.WriteLine( "ProjectBuild: run SboxBuild build-addons --seed-only for bundled projects, or specify an output directory." );
			return 1;
		}
		return BuildProject( projectPath, outputPath, seed );
	}

	static string GetArgument( string[] args, string name )
	{
		var i = Array.IndexOf( args, name );
		return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
	}

	/// <summary>
	/// Compiles a project in Release and writes its assemblies into <paramref name="outputPath"/>.
	/// </summary>
	static int BuildProject( string projectPath, string outputPath, bool seed )
	{
		var project = Project.AddFromFile( projectPath );
		outputPath ??= Path.Combine( project.GetRootPath(), ".bin" );

		var compiler = project.Compiler;
		if ( compiler is null )
		{
			Console.Error.WriteLine( $"ProjectBuild: {projectPath} has no code to compile" );
			return 1;
		}

		var settings = compiler.GetConfiguration() with
		{
			ReleaseMode = Compiler.ReleaseMode.Release
		};
		compiler.SetConfiguration( settings );
		compiler.PrepareCacheKey = seed;
		if ( compiler.PrepareCacheKey )
			compiler.UseAbsoluteSourcePaths = false;

		bool success = SyncContext.RunBlocking( Project.CompileAsync() );
		if ( !success )
		{
			Console.Error.WriteLine( $"ProjectBuild: {project.Config.FullIdent} failed to compile" );
			return 1;
		}

		if ( seed && compiler.Output.CacheKey is null )
		{
			Console.Error.WriteLine( $"ProjectBuild: could not identify the build inputs for {compiler.AssemblyName}" );
			return 1;
		}

		if ( seed )
		{
			AssemblyDiskCache.Write( outputPath, compiler.Output.CacheKey, compiler.Output.AssemblyData );
		}
		else if ( !CopyCompilerOutput( project, outputPath ) )
		{
			return 1;
		}

		Console.WriteLine( $"ProjectBuild: compiled to {outputPath}" );
		return 0;
	}

	/// <summary>
	/// Copies a project's assemblies to the requested output directory.
	/// </summary>
	static bool CopyCompilerOutput( Project project, string outputPath )
	{
		var copied = 0;

		foreach ( var assembly in project.AssemblyFileSystem.FindFile( "", "*.dll", true ) )
		{
			var bytes = project.AssemblyFileSystem.ReadAllBytes( assembly ).ToArray();
			System.IO.Directory.CreateDirectory( outputPath );
			System.IO.File.WriteAllBytes( Path.Combine( outputPath, Path.GetFileName( assembly ) ), bytes );
			copied++;
		}

		if ( copied == 0 )
		{
			Console.Error.WriteLine(
				$"ProjectBuild: {project.Config?.FullIdent ?? project.GetRootPath()} compiled no assemblies - " +
				$"nothing to copy to {Path.Combine( project.GetRootPath(), ".bin" )}" );
			return false;
		}

		Console.WriteLine( $"ProjectBuild: copied {copied} assemblies for {project.Config?.FullIdent}" );
		return true;
	}
}
