using System.Runtime.InteropServices;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary><see cref="SpirvInvariance"/>: which modules get their positions marked, and that nothing else in them changes.</summary>
[TestClass]
public class SpirvInvarianceTests
{
	const uint Vertex = 0, Fragment = 4;

	static readonly uint[] Header = [0x07230203, 0x00010600, 0, 10, 0];
	static readonly uint[] PositionVariable = Op( 71, 5, 11, 0 );
	static readonly uint[] PositionMember = Op( 72, 6, 1, 11, 0 );
	static readonly uint[] OtherBuiltIn = Op( 71, 7, 11, 42 );
	static readonly uint[] Void = Op( 19, 2 );

	static uint[] Op( uint op, params uint[] operands ) => [(uint)(operands.Length + 1) << 16 | op, .. operands];
	static uint[] Entry( uint model ) => Op( 15, model, 1, 0x6E69616D, 0 );
	static byte[] Module( params uint[][] instructions ) => MemoryMarshal.AsBytes<uint>( [.. Header, .. instructions.SelectMany( i => i )] ).ToArray();

	[TestMethod]
	public void MarksAPositionVariable() => CollectionAssert.AreEqual(
		Module( Entry( Vertex ), Op( 71, 5, 18 ), OtherBuiltIn, PositionVariable, Void ),
		SpirvInvariance.MarkPositions( Module( Entry( Vertex ), OtherBuiltIn, PositionVariable, Void ) ) );

	[TestMethod]
	public void MarksAPositionInABlock() => CollectionAssert.AreEqual(
		Module( Entry( Vertex ), Op( 72, 6, 1, 18 ), PositionMember, Void ),
		SpirvInvariance.MarkPositions( Module( Entry( Vertex ), PositionMember, Void ) ) );

	[TestMethod]
	public void LeavesModulesWithNothingToMark()
	{
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Entry( Fragment ), PositionVariable, Void ) ), "a fragment shader" );
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Entry( Vertex ), OtherBuiltIn, Void ) ), "no position" );
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Entry( Vertex ), PositionVariable, Op( 71, 5, 18 ), Void ) ), "marked already" );
		Assert.IsNull( SpirvInvariance.MarkPositions( [] ), "empty" );
	}

	[TestMethod]
	public void LeavesMalformedModules()
	{
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Entry( Vertex ), PositionVariable, [0] ) ), "a zero-length instruction" );
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Entry( Vertex ), PositionVariable, [9u << 16 | 19] ) ), "an instruction past the end" );
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Entry( Vertex ), PositionVariable, Op( 71, 5 ) ) ), "a decoration cut short" );
		Assert.IsNull( SpirvInvariance.MarkPositions( Module( Op( 15 ), PositionVariable ) ), "an entry point cut short" );
	}
}
