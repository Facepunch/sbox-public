using Borealis.Shaders;
using Borealis.Slang;
using System;
using System.IO;

namespace Editor;

public static partial class AssetSystem
{
	static readonly Dictionary<string, (DateTime Written, PassModule Module)> describedModules = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The engine's module of a core shader only a module describes (<c>shaders/standard.shader</c>, or
	/// <c>shaders/complex.shader</c> standing for it: <see cref="ShaderAliases"/>), as materialsystem2 finds it: a
	/// Slang <c>.shader</c> for the one it stands for (a VFX <c>.shader</c> in core is left from an older engine and doesn't count).
	/// Null for any other shader.
	/// </summary>
	internal static PassModule CoreModuleOf( string shader )
	{
		if ( MaterialCompile.ShaderName( shader ) is not { } name || EngineFileSystem.Root?.GetFullPath( "/core" ) is not { } core ) return null;
		var standsFor = ShaderAliases.Resolve( name );
		var path = ShaderFormat.SlangSourceBeside( Path.Combine( core, standsFor ) ) ?? ShaderFormat.SlangSourceBeside( Path.Combine( core, name ) );
		return path is not null ? DescribedModule( path ) : null;
	}

	/// <summary>A module read once while its file is unchanged, its includes found beside it and in the engine's shaders.</summary>
	static PassModule DescribedModule( string path )
	{
		var written = File.GetLastWriteTimeUtc( path );
		lock ( describedModules )
		{
			if ( describedModules.TryGetValue( path, out var known ) && known.Written == written ) return known.Module;
			var folders = new List<string> { Path.GetDirectoryName( path ) };
			if ( EngineFileSystem.Root?.GetFullPath( "/core/shaders" ) is { } core && Directory.Exists( core ) ) folders.Add( core );
			var module = PassModule.Read( path, [.. folders] );
			describedModules[path] = (written, module);
			return module;
		}
	}
}
