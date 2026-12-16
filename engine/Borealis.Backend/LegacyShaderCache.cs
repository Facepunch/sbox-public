using Borealis.Shaders;
using Borealis.Slang;
using System.IO;
using System.Linq;

namespace Borealis.Backend;

/// <summary>
/// SPIR-V for converted Source 2 packages. Key the original artifact before conversion.
/// The runtime checks the exact stage, defines and GPU layout. Editor caches still check every input.
/// </summary>
internal static class LegacyShaderCache
{
	internal static string Key( PassModule module, StageKind kind, IReadOnlyDictionary<string, int> values, int abi )
	{
		var combos = string.Join( ';', values.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) );
		return CompileCache.Hash( $"package|{abi}|{module.PackageIdentity ?? CompileCache.Hash( module.Text )}|{kind}|{module.IsGenericForm}|{combos}" );
	}

	internal static CompiledPassStage Load( string folder, PassModule module, StageKind kind, IReadOnlyDictionary<string, int> values, out string key )
	{
		key = Key( module, kind, values, ShaderFile.AbiVersion );
		var path = Path.Combine( folder, "packages", key + ".bin" );
		try
		{
			if ( File.Exists( path ) && Read( File.ReadAllBytes( path ), key, kind ) is { } ready ) return ready;
			// Before the cache stored its own ABI, Borealis wrote ABI 4 stages.
			if ( ShaderFile.Compatibility( 4 ) != ShaderLoadAction.Load ) return null;

			// Older caches have no ABI field. Match the complete key of a shipped Borealis build. No
			// native compiler or optimizer is loaded to query its version, even on a player's first run.
			var stage = SlangCompiler.StageKey( module, kind, values, out _ );
			var old = PassCache.Place( folder, stage, module, legacy: true );
			if ( !File.Exists( old ) ) return null;
			var bytes = File.ReadAllBytes( old );
			for ( int version = 41; version >= 39; version-- )
			{
				foreach ( var optimizer in PreviousOptimizers )
				{
					var identity = $"{version}:slang 2026.14:{optimizer}";
					if ( Read( bytes, PassCache.KeyForIdentity( identity, stage, module ), kind ) is not { } cached ) continue;
					Save( folder, key, cached );
					return cached;
				}
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		return null;
	}

	static readonly string[] PreviousOptimizers = ["v2026.3 vulkan1.2 scalar r1:" + SpirvOptimizer.DefaultRecipe, "none"];

	static CompiledPassStage Read( byte[] bytes, string key, StageKind kind ) =>
		ShaderCacheFile.TryRead( bytes, key, null, ( r, dependencies ) => ShaderBinary.ReadPassStage( r, dependencies, true ), out var stage )
			&& stage.Stage.Stage == kind ? stage : null;

	internal static void Save( string folder, string key, CompiledPassStage stage )
	{
		var bytes = ShaderCacheFile.Write( key, [], w => ShaderBinary.WritePassStage( w, stage ) );
		ShaderCacheFile.Save( Path.Combine( folder, "packages", key + ".bin" ), bytes );
	}
}
