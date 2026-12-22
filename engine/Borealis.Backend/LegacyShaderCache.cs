using Borealis.Shaders;
using Borealis.Slang;
using Borealis.Vulkan;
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
			// native compiler is loaded to query its version, even on a player's first run.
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

	// Part of the on-disk key for versions 39 to 41. Keep the exact text used by those builds.
	internal const string ReleaseOptimizer = "v2026.3 vulkan1.2 scalar r1:--wrap-opkill --eliminate-dead-branches --merge-return --inline-entry-points-exhaustive --eliminate-dead-functions " +
		"--eliminate-dead-code-aggressive --private-to-local --scalar-replacement=100 --ccp --simplify-instructions --convert-local-access-chains " +
		"--eliminate-local-single-block --eliminate-dead-code-aggressive --vector-dce -Os";

	static readonly string[] PreviousOptimizers = [ReleaseOptimizer, "none"];

	static CompiledPassStage Read( byte[] bytes, string key, StageKind kind ) =>
		ShaderCacheFile.TryRead( bytes, key, null, ( r, dependencies ) => Validate( ShaderBinary.ReadPassStage( r, dependencies, true ) ), out var stage )
			&& stage?.Stage.Stage == kind ? stage : null;

	static CompiledPassStage Validate( CompiledPassStage stage )
	{
		// Old reflection kept only the first variable at a binding. Check the actual bytecode before
		// reusing a converted package, preserving sparse samplers that don't collide with another resource.
		if ( stage.Stage.Bindings.Any( b => b.Set is ShaderAbi.VertexSet or ShaderAbi.FragmentSet && b.Binding >= ShaderAbi.TextureBase ) )
		{
			// Reflection sorts by set and binding, so aliases are adjacent.
			var bindings = SpirvReflection.Read( stage.Stage.Spirv ).Bindings;
			for ( int i = 1; i < bindings.Count; i++ )
			{
				var a = bindings[i - 1];
				var b = bindings[i];
				if ( a.Set == b.Set && a.Binding == b.Binding && a.Set is ShaderAbi.VertexSet or ShaderAbi.FragmentSet
					&& (a.Type == BindingType.Sampler) != (b.Type == BindingType.Sampler) ) return null;
			}
		}
		return stage;
	}

	internal static void Save( string folder, string key, CompiledPassStage stage )
	{
		var bytes = ShaderCacheFile.Write( key, [], w => ShaderBinary.WritePassStage( w, stage ) );
		ShaderCacheFile.Save( Path.Combine( folder, "packages", key + ".bin" ), bytes );
	}
}
