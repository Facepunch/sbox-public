using Borealis.Source2.Shaders;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace BorealisTests;

/// <summary>
/// Compiled material expressions run with a step budget and checked control flow targets: a cycle fails promptly instead of
/// hanging shader-state evaluation, a target past the end fails, and a target at the end stops the program as running off
/// it does.
/// </summary>
[TestClass]
public class ShaderExpressionBoundsTests
{
	static byte[] Literal( float value ) => [7, .. BitConverter.GetBytes( value )];
	static byte[] At( int offset ) => [(byte)offset, (byte)(offset >> 8)];

	static bool Evaluate( byte[] code, out float value )
	{
		// Run off the test thread so a hang fails the test instead of the run
		var run = Task.Run( () => (ShaderExpression.TryEvaluate( code, new ShaderExpressionContext(), out var v ), v.X) );
		Assert.IsTrue( run.Wait( TimeSpan.FromSeconds( 10 ) ), "the evaluation finishes" );
		value = run.Result.X;
		return run.Result.Item1;
	}

	[TestMethod]
	public void CyclesFail()
	{
		Assert.IsFalse( Evaluate( [2, .. At( 0 )], out _ ), "a jump to itself" );
		Assert.IsFalse( Evaluate( [.. Literal( 1 ), 1, 2, .. At( 5 )], out _ ), "a loop that keeps its stack" );

		// A conditional jump whose both targets loop back, with the condition pushed again each time
		byte[] conditional = [.. Literal( 1 ), 4, .. At( 0 ), .. At( 0 )];
		Assert.IsFalse( Evaluate( conditional, out _ ) );
	}

	[TestMethod]
	public void FiniteLoopsRun()
	{
		// t0 = 0; do t0 = t0 + 1 while ( t0 < 1000 ); return t0
		byte[] code = [
			.. Literal( 0 ), 8, 0,
			9, 0, .. Literal( 1 ), 19, 8, 0,
			9, 0, .. Literal( 1000 ), 17, 4, .. At( 7 ), .. At( 30 ),
			9, 0, 0,
		];
		Assert.IsTrue( Evaluate( code, out var value ) );
		Assert.AreEqual( 1000f, value );
	}

	[TestMethod]
	public void TargetsPastTheEndFail()
	{
		byte[] jump = [.. Literal( 1 ), 2, .. At( 0xFF )];
		Assert.IsFalse( Evaluate( jump, out _ ), "a jump past the end" );

		byte[] call = [.. Literal( 1 ), 3, .. At( 9 )];
		Assert.IsFalse( Evaluate( call, out _ ), "a call past the end" );

		byte[] branch = [.. Literal( 1 ), .. Literal( 1 ), 4, .. At( 0x100 ), .. At( 0 )];
		Assert.IsFalse( Evaluate( branch, out _ ), "a conditional target past the end" );
	}

	[TestMethod]
	public void TargetsAtTheEndStop()
	{
		byte[] jump = [.. Literal( 4 ), 2, .. At( 8 )];
		Assert.IsTrue( Evaluate( jump, out var value ), "a jump to the end stops the program" );
		Assert.AreEqual( 4f, value );

		byte[] branch = [.. Literal( 5 ), .. Literal( 0 ), 4, .. At( 0 ), .. At( 15 )];
		Assert.IsTrue( Evaluate( branch, out value ), "an untaken branch to the end stops it too" );
		Assert.AreEqual( 5f, value );
	}
}
