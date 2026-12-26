using Sandbox.Internal;

namespace Sandbox;

/// <summary>
/// Prepares a package's shaders behind the loading screen. Only missing conversions for incompatible
/// GPU layouts may invoke Slang. Draws require a prepared executable.
/// </summary>
internal static class PackageShaderWarmup
{
	/// <summary>
	/// Where a mount's files go: the device's <see cref="RenderBackend.CompilePackageShaders"/> by default, replaced by tests.
	/// </summary>
	internal static Func<string, IReadOnlyList<string>, bool> Handler { get; set; } = RenderBackend.CompilePackageShadersOnDefault;

	/// <summary>
	/// Hand a mounting package's compiled shaders, materials and maps (<paramref name="files"/>, its local paths to their files
	/// on disk) to <see cref="Handler"/>; shaders the core content has too are left out, since the core's win. A map tells the
	/// device that the package's shaders draw static world geometry. False when there's nothing to hand over or the device
	/// doesn't compile them.
	/// </summary>
	internal static bool Start( RedirectFileSystem files, string package )
	{
		if ( files is null ) return false;
		if ( Handler == RenderBackend.CompilePackageShadersOnDefault && (Application.IsHeadless || !RenderBackend.TakesCompiledShaders) )
			return false;

		var shaders = 0;
		var paths = new List<string>();
		foreach ( var local in files.Files.Keys )
		{
			var name = local.FullName;
			var shader = name.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase );
			var map = name.EndsWith( ".vpk", StringComparison.OrdinalIgnoreCase ) && name.Replace( '\\', '/' ).Contains( "maps/", StringComparison.OrdinalIgnoreCase );
			if ( !shader && !map && !name.EndsWith( ".vmat_c", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( shader && EngineFileSystem.CoreContent?.FileExists( name ) == true ) continue;

			paths.Add( files.ConvertPathToInternal( local ) );
			if ( shader ) shaders++;
		}

		if ( shaders == 0 ) return false;
		try
		{
			return Handler( package, paths );
		}
		catch ( Exception e )
		{
			// Never a reason for the mount to fail: a missing executable reports an error on draw
			Log.Warning( e, $"{package}: couldn't start compiling its shaders on mount: {e.Message}" );
			return false;
		}
	}
}
