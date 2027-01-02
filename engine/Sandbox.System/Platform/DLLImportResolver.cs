using System.Reflection;
using System.Runtime.InteropServices;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

internal static class DLLImportResolver
{
	[SkipHotload]
	private static readonly ConditionalWeakTable<Assembly, object> registeredAssemblies = new();
	private static bool subscribed;

	internal static void SetupResolvers()
	{
		lock ( registeredAssemblies )
		{
			if ( !subscribed )
			{
				AppDomain.CurrentDomain.AssemblyLoad += ( _, args ) => TryRegister( args.LoadedAssembly );
				subscribed = true;
			}
		}

		// Register for all currently loaded assemblies
		foreach ( var assembly in AppDomain.CurrentDomain.GetAssemblies() )
			TryRegister( assembly );
	}

	private static void TryRegister( Assembly assembly )
	{
		if ( assembly.IsDynamic )
			return;

		// Different load contexts can contain assemblies with the same name. Track the instances without retaining them.
		lock ( registeredAssemblies )
		{
			if ( registeredAssemblies.TryGetValue( assembly, out _ ) )
				return;

			try
			{
				NativeLibrary.SetDllImportResolver( assembly, ResolveFromNativePath );
			}
			catch ( InvalidOperationException )
			{
				// A library (for example meshoptimizer) may have installed its own resolver before the engine starts.
				// The runtime permits only one resolver per assembly; keep the library's resolver on re-init too.
			}

			registeredAssemblies.Add( assembly, new object() );
		}
	}

	// The runtime asks once per imported function, and some libraries import thousands of them.
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IntPtr> handles = new();
	private static int warnedMissingFontconfig;

	internal static string GetMissingLinuxDependencyHint( string libraryName, Func<string, bool> canLoadLibrary )
	{
		if ( libraryName is not ("libSkiaSharp" or "SkiaSharp") )
			return null;

		if ( canLoadLibrary( "libfontconfig.so.1" ) )
			return null;

		return "Failed to load libSkiaSharp.so because libfontconfig.so.1 is missing. Install libfontconfig1 (Debian/Ubuntu) or fontconfig (Fedora/Arch).";
	}

	private static IntPtr ResolveFromNativePath( string libraryName, Assembly assembly, DllImportSearchPath? searchPath )
	{
		if ( handles.TryGetValue( libraryName, out var handle ) ) return handle;

		handle = Load( libraryName );
		if ( handle != IntPtr.Zero ) handles[libraryName] = handle;
		return handle;
	}

	private static IntPtr Load( string libraryName )
	{
		// Specifically for fucking steam_api without using a preprocessor if statement on Platform.cs
		// should try to aim to have one set of "managed" binaries without platform specific variants
		if ( libraryName == "steam_api64" && !OperatingSystem.IsWindows() )
		{
			libraryName = "libsteam_api";
		}

		var nativeName = true switch
		{
			_ when OperatingSystem.IsWindows() => $"{libraryName}.dll",
			_ when OperatingSystem.IsMacOS() => $"{libraryName}.dylib",
			_ when OperatingSystem.IsLinux() => $"{libraryName}.so",
			_ => libraryName
		};

		if ( NativeLibrary.TryLoad( Path.Combine( NativeLibraryPaths.Current, nativeName ), out var handle ) )
		{
			return handle;
		}

		// Our own Linux and macOS libraries are named the usual way (libmeshopt.so)
		if ( !OperatingSystem.IsWindows() && NativeLibrary.TryLoad( Path.Combine( NativeLibraryPaths.Current, $"lib{nativeName}" ), out handle ) )
		{
			return handle;
		}

		if ( OperatingSystem.IsLinux() && Interlocked.CompareExchange( ref warnedMissingFontconfig, 0, 0 ) == 0 )
		{
			var hint = GetMissingLinuxDependencyHint( libraryName, static dep =>
			{
				if ( !NativeLibrary.TryLoad( dep, out var depHandle ) )
					return false;

				NativeLibrary.Free( depHandle );
				return true;
			} );

			if ( hint is not null && Interlocked.Exchange( ref warnedMissingFontconfig, 1 ) == 0 )
			{
				Log.Error( hint );
			}
		}

		return IntPtr.Zero;
	}
}
