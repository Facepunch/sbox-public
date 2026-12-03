using Sandbox;
using Sandbox.Tasks;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Facepunch.ProjectBuild;

class Program
{
	[STAThread]
	public static int Main( string[] args )
	{
		var projectPath = GetArgument( args, "--project" ) ?? "addons/menu/.sbproj";
		var outputPath = GetArgument( args, "--out" );

		if ( !string.IsNullOrEmpty( outputPath ) )
		{
			outputPath = Path.GetFullPath( outputPath );
		}

		Project.DisableAssemblyCache = true;
		Project.SkipEditorCompilation = Array.IndexOf( args, "--runtime-only" ) >= 0;
		using var appSystem = new ToolAppSystem();
		return BuildProject( Path.GetFullPath( projectPath ), outputPath );
	}

	static string GetArgument( string[] args, string name )
	{
		var i = Array.IndexOf( args, name );
		return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
	}

	/// <summary>
	/// Compiles a project in Release and writes its assemblies into <paramref name="outputPath"/>.
	/// </summary>
	static int BuildProject( string projectPath, string outputPath = null )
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

		bool success = SyncContext.RunBlocking( Project.CompileAsync() );
		if ( !success )
		{
			Console.Error.WriteLine( $"ProjectBuild: {project.Config.FullIdent} failed to compile" );
			return 1;
		}

		if ( project.IsBundledGame() )
			WriteBundledGameCache( project, outputPath );
		else if ( !CopyCompilerOutput( project, outputPath ) )
			return 1;

		Console.WriteLine( $"ProjectBuild: compiled to {outputPath}" );
		return 0;
	}

	static void WriteBundledGameCache( Project project, string outputPath )
	{
		var compiler = project.Compiler;
		var archive = compiler.Output.Archive.Serialize();
		var directory = SyncContext.RunBlocking( project.GetBuiltGameAssemblyCachePathAsync( outputPath, archive ) );
		var archiveName = $"{compiler.AssemblyName}.cll";
		var assemblyName = $"{compiler.AssemblyName}.dll";

		System.IO.Directory.CreateDirectory( outputPath );
		using var cacheLock = new FileStream( Path.Combine( outputPath, $"{compiler.AssemblyName}.lock" ),
			FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose );
		System.IO.Directory.CreateDirectory( directory );
		Project.WriteCacheFile( Path.Combine( directory, assemblyName ), path => File.WriteAllBytes( path, compiler.Output.AssemblyData ) );
		Project.WriteCacheFile( Path.Combine( directory, archiveName ), path => File.WriteAllBytes( path, archive ) );

		foreach ( var previous in new DirectoryInfo( outputPath ).EnumerateDirectories() )
		{
			if ( previous.FullName == directory || !Regex.IsMatch( previous.Name, "^[0-9a-f]{16}-[0-9a-f]{16}$" ) ||
				previous.Attributes.HasFlag( FileAttributes.ReparsePoint ) )
				continue;

			var previousArchive = Path.Combine( previous.FullName, archiveName );
			var previousAssembly = Path.Combine( previous.FullName, assemblyName );
			if ( !File.Exists( previousArchive ) && !File.Exists( previousAssembly ) )
				continue;

			try
			{
				File.Delete( previousArchive );
				File.Delete( previousAssembly );
				if ( !previous.EnumerateFileSystemInfos().Any() )
					previous.Delete();
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				Console.Error.WriteLine( $"ProjectBuild: could not remove old cache files from {previous.FullName}: {e.Message}" );
			}
		}
	}

	/// <summary>Copies a project's assemblies to its .bin. False when there were none.</summary>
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
