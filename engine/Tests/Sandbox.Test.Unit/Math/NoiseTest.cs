using System;
using Sandbox.Utility;

namespace MathTests;

[TestClass]
public class NoiseTest
{
	static void TestNoiseFunction( Func<Vector3, float> fn )
	{
		var random = new Random( 1234 );
		var min = float.PositiveInfinity;
		var max = float.NegativeInfinity;

		for ( int i = 0; i < 128; i++ )
		{
			var v = new Vector3( random.NextSingle(), random.NextSingle(), random.NextSingle() ) * 400 - 200;
			var val = fn( v );

			Assert.IsTrue( float.IsFinite( val ) && val >= 0 && val <= 1, $"Noise at {v}: {val}" );
			Assert.AreEqual( val, fn( v ), "Noise must be deterministic at the same point" );
			min = Math.Min( min, val );
			max = Math.Max( max, val );
		}

		Assert.IsTrue( max - min > 0.1f, "A constant in-range result is not noise" );
	}

	[TestMethod]
	public void Perlin1()
	{
		TestNoiseFunction( v => Noise.Perlin( v.x ) );
	}

	[TestMethod]
	public void Perlin2()
	{
		TestNoiseFunction( ( v ) => Noise.Perlin( v.x, v.y ) );
	}

	[TestMethod]
	public void Perlin3()
	{
		TestNoiseFunction( ( v ) => Noise.Perlin( v.x, v.y, v.z ) );
	}

	[TestMethod]
	public void Simplex1()
	{
		TestNoiseFunction( v => Noise.Simplex( v.x ) );
	}

	[TestMethod]
	public void Simplex2()
	{
		TestNoiseFunction( ( v ) => Noise.Simplex( v.x, v.y ) );
	}

	[TestMethod]
	public void Simplex3()
	{
		TestNoiseFunction( ( v ) => Noise.Simplex( v.x, v.y, v.z ) );
	}

	[TestMethod]
	public void Fbm1()
	{
		TestNoiseFunction( v => Noise.Fbm( 5, v.x ) );
	}

	[TestMethod]
	public void Fbm2()
	{
		TestNoiseFunction( ( v ) => Noise.Fbm( 5, v.x, v.y ) );
	}

	[TestMethod]
	public void Fbm3()
	{
		TestNoiseFunction( ( v ) => Noise.Fbm( 5, v.x, v.y, v.z ) );
	}
}
