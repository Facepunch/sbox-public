using System;
using System.Collections.Generic;
using Borealis.Source2.Shaders;

namespace BorealisTests;

/// <summary>
/// A mode drawn by another shader (<c>Depth( "depth_only.shader" )</c>), whose own mode may fall back again
/// (<see cref="ShaderLibrary.ResolveFallbacks"/>): the chain is followed to the shader that draws the mode, the material's
/// features carried over by name at each hop, and a chain that leads back to a shader already passed draws nothing instead
/// of recursing for ever.
/// </summary>
[TestClass]
public class ShaderFallbacksTests
{
	static ShaderFile Shader( string name, string fallback, params string[] features )
	{
		var combos = Array.ConvertAll( features, f => new ShaderCombo { Name = f, Max = 3, FeatureIndex = -1 } );
		return ShaderFile.FromModule( $"shaders/{name}.shader", [new ShaderMode { Name = "Depth", Fallback = fallback, Settings = [] }], combos, [] );
	}

	static int Resolve( Dictionary<string, ShaderFile> shaders, ShaderFile start, ReadOnlySpan<int> features, Span<int> carried, out ShaderFile drawn )
	{
		drawn = start;
		var mode = start.Mode( "Depth" );
		return ShaderLibrary.ResolveFallbacks( path => shaders.GetValueOrDefault( path ), ref drawn, ref mode, "Depth", features, carried );
	}

	[TestMethod]
	public void AShaderFallingBackToItselfDrawsNothing()
	{
		var a = Shader( "a", "a.shader", "F_X" );
		var shaders = new Dictionary<string, ShaderFile> { ["shaders/a.shader"] = a };
		Assert.AreEqual( -1, Resolve( shaders, a, [1], stackalloc int[64], out _ ) );
	}

	[TestMethod]
	public void ACycleFurtherDownTheChainDrawsNothing()
	{
		var a = Shader( "a", "b.shader", "F_X" );
		var b = Shader( "b", "c.shader", "F_X" );
		var c = Shader( "c", "b.shader", "F_X" );
		var shaders = new Dictionary<string, ShaderFile> { ["shaders/a.shader"] = a, ["shaders/b.shader"] = b, ["shaders/c.shader"] = c };
		Assert.AreEqual( -1, Resolve( shaders, a, [1], stackalloc int[64], out _ ), "A -> B -> C -> B" );

		// Back to where it started, two hops on
		var back = Shader( "c", "a.shader", "F_X" );
		shaders["shaders/c.shader"] = back;
		Assert.AreEqual( -1, Resolve( shaders, a, [1], stackalloc int[64], out _ ), "A -> B -> C -> A" );
	}

	[TestMethod]
	public void AValidChainCarriesFeaturesByNameAtEachHop()
	{
		// A's F_X = 1, F_Y = 2; B declares them the other way round, and C has F_Z (not in B: 0) then F_X
		var a = Shader( "a", "b.shader", "F_X", "F_Y" );
		var b = Shader( "b", "c.shader", "F_Y", "F_X" );
		var c = Shader( "c", null, "F_Z", "F_X" );
		var shaders = new Dictionary<string, ShaderFile> { ["shaders/a.shader"] = a, ["shaders/b.shader"] = b, ["shaders/c.shader"] = c };
		Span<int> carried = stackalloc int[64];
		var count = Resolve( shaders, a, [1, 2], carried, out var drawn );
		Assert.AreSame( c, drawn, "the last of the chain draws the mode" );
		Assert.AreEqual( 2, count );
		Assert.AreEqual( 0, carried[0], "F_Z: in none before it" );
		Assert.AreEqual( 1, carried[1], "F_X: carried from A through B" );

		// One hop: B gets A's values in its own order
		var one = Shader( "b", null, "F_Y", "F_X" );
		shaders["shaders/b.shader"] = one;
		Assert.AreEqual( 2, Resolve( shaders, a, [1, 2], carried, out drawn ) );
		Assert.AreSame( one, drawn );
		Assert.AreEqual( 2, carried[0] );
		Assert.AreEqual( 1, carried[1] );
	}

	[TestMethod]
	public void AFallbackThatDoesntLoadOrLacksTheModeDrawsNothing()
	{
		var a = Shader( "a", "missing.shader", "F_X" );
		Assert.AreEqual( -1, Resolve( new Dictionary<string, ShaderFile>(), a, [1], stackalloc int[64], out _ ) );

		var other = ShaderFile.FromModule( "shaders/other.shader", [new ShaderMode { Name = "Forward", Settings = [] }], [], [] );
		var b = Shader( "b", "other.shader", "F_X" );
		Assert.AreEqual( -1, Resolve( new Dictionary<string, ShaderFile> { ["shaders/other.shader"] = other }, b, [1], stackalloc int[64], out _ ) );
	}
}
