using Sandbox.Engine;

namespace Sandbox;

/// <summary>Supplies engine lifetime and profiling policy to the shared font loader.</summary>
internal static class EngineFontLoader
{
	static readonly ProfileScope LoadAllScope = new( "FontManager.LoadAll" );

	internal static void LoadAll( this FontManager fonts, BaseFileSystem fileSystem )
	{
		using var scope = LoadAllScope.Start();
		fonts.LoadAll( fileSystem, GlobalContext.Current == GlobalContext.Menu );
	}
}
