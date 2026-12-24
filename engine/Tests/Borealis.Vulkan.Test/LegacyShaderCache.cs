using Borealis.Slang;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>Legacy cache fixtures deliberately exercise source recovery and old compiler archive versions.</summary>
internal static class LegacyShaderCache
{
	internal static Task<OfflineResult> CompileLegacyCacheAsync( this SlangCompiler compiler, string source, string output = null, Action<string> log = null, IReadOnlyList<string> vertexDefines = null )
		=> compiler.CompileCacheAsync( source, output ?? SlangOutput.PathOf( source ), log, vertexDefines );
}
