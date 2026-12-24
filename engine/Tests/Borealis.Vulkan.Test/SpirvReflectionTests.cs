using Borealis.Shaders;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

[TestClass]
public class SpirvReflectionTests
{
	[TestMethod]
	[DataRow( 11, false )]
	[DataRow( 13, true )]
	public void CoverageRequiresADirectBranchToTheMerge( int merge, bool canRewrite )
	{
		// Merging at %11 would skip the definition of %14, even though there's no phi.
		// Merging at %13 makes both paths compute %14 before the store.
		ReadOnlySpan<uint> fragment = [
			0x07230203, 0x00010600, 0, 15, 0,
			2u << 16 | 17, 1,                   // OpCapability Shader
			3u << 16 | 14, 0, 1,                // OpMemoryModel Logical GLSL450
			6u << 16 | 15, 4, 1, 0x6e69616d, 0, 2, // OpEntryPoint Fragment %1 "main" %2
			3u << 16 | 16, 1, 7,                // OpExecutionMode %1 OriginUpperLeft
			4u << 16 | 71, 2, 30, 0,            // OpDecorate %2 Location 0
			2u << 16 | 19, 3,                   // %3 = OpTypeVoid
			3u << 16 | 33, 4, 3,                // %4 = OpTypeFunction %3
			2u << 16 | 20, 5,                   // %5 = OpTypeBool
			3u << 16 | 41, 5, 6,                // %6 = OpConstantTrue %5
			3u << 16 | 22, 7, 32,               // %7 = OpTypeFloat 32
			4u << 16 | 43, 7, 8, 0x3f800000,    // %8 = OpConstant %7 1
			4u << 16 | 32, 9, 3, 7,             // %9 = OpTypePointer Output %7
			4u << 16 | 59, 9, 2, 3,             // %2 = OpVariable %9 Output
			5u << 16 | 54, 3, 1, 0, 4,          // %1 = OpFunction %3 None %4
			2u << 16 | 248, 10,                 // %10 = OpLabel
			3u << 16 | 247, (uint)merge, 0,     // OpSelectionMerge
			4u << 16 | 250, 6, 12, 13,          // OpBranchConditional %6 %12 %13
			2u << 16 | 248, 12,                 // %12 = OpLabel
			1u << 16 | 252,                     // OpKill
			2u << 16 | 248, 13,                 // %13 = OpLabel
			5u << 16 | 129, 7, 14, 8, 8,        // %14 = OpFAdd %7 %8 %8
			2u << 16 | 249, 11,                 // OpBranch %11
			2u << 16 | 248, 11,                 // %11 = OpLabel
			3u << 16 | 62, 2, 14,               // OpStore %2 %14
			1u << 16 | 253,                     // OpReturn
			1u << 16 | 56                       // OpFunctionEnd
		];

		var rewritten = SpirvReflection.CoverageForKills( MemoryMarshal.AsBytes( fragment ) );
		Assert.AreEqual( canRewrite, rewritten is not null );
	}
}
