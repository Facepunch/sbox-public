using Sandbox.Engine;
using System;
using System.Diagnostics;
using System.IO;

namespace Sandbox;

/// <summary>
/// On macOS, dyld keeps libraries with thread-local storage mapped after dlclose. Reopening
/// engine2 then reuses a resource system in shutdown and skips native command registration.
/// Give each integration test boot its own engine libraries, including the first boot.
/// </summary>
internal sealed class MacTestAppSystem : TestAppSystem
{
	DirectoryInfo libraries;

	public override void Init()
	{
		// Shutdown cleared the game's resources. Graphics creates materials in PreInit,
		// before GameInstanceDll.Bootstrap would normally reset this context.
		if ( Application.IsShuttingDown )
			GlobalContext.Game.Reset();

		var source = Path.GetFullPath( Path.Combine( GameFolder(), NetCore.NativeDllPath ) );
		libraries = Directory.CreateTempSubdirectory( "sbox-test-engine-" );
		try
		{
			PrepareLibraries( source, libraries.FullName );
			NetCore.NativeDllPath = libraries.FullName + Path.DirectorySeparatorChar;
			base.Init();
		}
		catch
		{
			RemoveLibraries();
			throw;
		}
		finally
		{
			NetCore.NativeDllPath = source;
		}
	}

	public override void Shutdown()
	{
		try
		{
			base.Shutdown();
		}
		finally
		{
			RemoveLibraries();
		}
	}

	void RemoveLibraries()
	{
		libraries?.Delete( recursive: true );
		libraries = null;
	}

	static void PrepareLibraries( string source, string destination )
	{
		foreach ( var file in Directory.EnumerateFiles( source, "*.dylib" ) )
		{
			var name = Path.GetFileName( file );
			var copy = Path.Combine( destination, name );

			// tier0 locates modules beside itself and registers commands of its own.
			// Profiler.Initialize also renews the IDs from its native profiler registry.
			if ( name is not ("libengine2.dylib" or "libtier0.dylib" or "libfilesystem_stdio.dylib" or
				"libmaterialsystem2.dylib" or "libschemasystem.dylib" or "libmeshsystem.dylib" or "libanimationsystem.dylib") )
			{
				// SDL, Steam and the other dependencies stay shared across restarts.
				File.CreateSymbolicLink( copy, file );
				continue;
			}

			// A new path alone isn't enough. dyld matches a bare name to a loaded @rpath
			// install name before searching the current loader's directory.
			File.Copy( file, copy );
			RunTool( "/usr/bin/install_name_tool", "-id", $"@loader_path/{name}", copy );
			RunTool( "/usr/bin/codesign", "--force", "--sign", "-", copy );
		}
	}

	static void RunTool( string tool, params string[] arguments )
	{
		var start = new ProcessStartInfo( tool ) { UseShellExecute = false, RedirectStandardError = true };
		foreach ( var argument in arguments )
			start.ArgumentList.Add( argument );

		using var process = Process.Start( start );
		var error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		if ( process.ExitCode != 0 )
			throw new InvalidOperationException( $"{tool} failed to prepare the test engine ({process.ExitCode}): {error}" );
	}
}
