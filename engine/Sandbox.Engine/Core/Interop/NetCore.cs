internal static class NetCore
{
	// Keep the native runtime and its allocator alive for the process. On Windows this also keeps its native sentry.dll
	// ahead of the managed Sentry.dll in the loader: after an unload, the managed assembly shadows tier0's dependency.
	static readonly Lazy<IntPtr> nativeRuntime = new( () => System.Runtime.InteropServices.NativeLibrary.Load( System.IO.Path.Combine( NativeDllPath, Sandbox.Interop.GetNativeLibraryName( "tier0" ) ) ) );

	/// <summary>
	/// The native dll folder relative to a game folder, e.g bin/win64/. <see cref="NativeDllPath"/> is made absolute once
	/// interop initializes, so look for a game folder's native dlls with this instead.
	/// </summary>
	internal static string DefaultNativeDllPath => true switch
	{
		_ when OperatingSystem.IsWindows() => "bin/win64/",
		_ when OperatingSystem.IsLinux() => "bin/linuxsteamrt64/",
		_ when OperatingSystem.IsMacOS() => "bin/osxarm64/",
		_ => throw new PlatformNotSupportedException()
	};

	/// <summary>
	/// Interop will try to load dlls from this path, e.g bin/win64/
	/// </summary>
	internal static string NativeDllPath { get; set; } = DefaultNativeDllPath;

	/// <summary>
	/// Full path to one of our own executables sitting alongside this one, e.g. "sbox-dev" →
	/// "sbox-dev.exe" on Windows and "sbox-dev" everywhere else. Starting one of these wants
	/// the full path: without UseShellExecute the working directory isn't searched, and with
	/// it Linux hands the file to xdg-open, which opens a browser instead of running it.
	/// </summary>
	internal static string GetExecutablePath( string baseName )
	{
		var fileName = OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName;

		return System.IO.Path.Combine( AppContext.BaseDirectory, fileName );
	}

	/// <summary>
	/// From here we'll open the native dlls and inject our function pointers into them,
	/// and retrieve function pointers from them.
	/// </summary>
	internal static void InitializeInterop( string gameFolder )
	{
		LogRuntime();

		// make sure currentdir to the game folder. This is just to setr a baseline for the rest
		// of the managed system to work with - since they can all assume CurrentDirectory is
		// where you would expect it to be instead of in the fucking bin folder.
		System.Environment.CurrentDirectory = gameFolder;

		// NativeLibrary.TryLoad stopped resolving relative paths against the current directory in .NET 11.
		if ( !System.IO.Path.IsPathRooted( NativeDllPath ) )
			NativeDllPath = System.IO.Path.GetFullPath( System.IO.Path.Combine( gameFolder, NativeDllPath ) ) + System.IO.Path.DirectorySeparatorChar;

		if ( OperatingSystem.IsWindows() ) _ = nativeRuntime.Value;

		// engine is always initialized
		Managed.SandboxEngine.NativeInterop.Initialize();

		// The legacy shader include set ships inside engine2, not as files: shader compiles read it there when
		// core/shaders/legacy isn't on disk
		Borealis.Slang.LegacyShaders.Embedded = NativeEngine.EngineGlue.GetLegacyShaderSource;

		// Initialize native crash reporting (crashpad) as early as possible.
		if ( Sandbox.Engine.ErrorReporter.IsUsingSentry )
		{
			NativeErrorReporter.Init();
		}

		// set engine paths etc
		var exeName = OperatingSystem.IsWindows() ? "sbox.exe" : "sbox";
		NativeEngine.EngineGlobal.Plat_SetModuleFilename( System.IO.Path.Combine( gameFolder, exeName ) );
		NativeEngine.EngineGlobal.Plat_SetCurrentDirectory( $"{gameFolder}" );
	}

	static bool runtimeLogged;

	/// <summary>
	/// Which .NET the process runs on: its version, CoreLib's informational version (which carries the runtime's commit),
	/// the folder CoreLib came from, and its garbage collector (<see cref="Sandbox.ManagedHeap.Collector"/>) with the latency
	/// mode and, on Satori, the settings something set as the collector read them (<see cref="Sandbox.ManagedHeap.SatoriSettings"/>).
	/// The launchers take a runtime staged in game/bin/dotnet over the installed one.
	/// </summary>
	static void LogRuntime()
	{
		if ( runtimeLogged ) return;
		runtimeLogged = true;

		var coreLib = typeof( object ).Assembly;
		var version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>( coreLib )?.InformationalVersion ?? "unknown";
		var folder = System.IO.Path.GetDirectoryName( coreLib.Location );
		var settings = Sandbox.ManagedHeap.SatoriSettings();
		var gc = $"{Sandbox.ManagedHeap.Collector} ({System.Runtime.GCSettings.LatencyMode}{(settings.Length > 0 ? $"; {settings}" : "")})";
		new Logger( "Runtime" ).Info( $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, CoreLib {version}, from {folder}, GC {gc}" );
	}
}
