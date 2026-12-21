using System;
using System.Collections.Generic;

namespace MathTests;

[TestClass]
public class RotationTest
{
	private static bool AlmostEqual( float a, float b, float precision = 0.001f )
	{
		return a.AlmostEqual( b, precision );
	}

	private static bool AlmostEqual( Rotation a, Rotation b )
	{
		var forward = a.Forward.Dot( b.Forward );
		var right = a.Right.Dot( b.Right );
		var up = a.Up.Dot( b.Up );

		return AlmostEqual( forward, 1f ) && AlmostEqual( right, 1f ) && AlmostEqual( up, 1f );
	}

	private static bool AlmostEqual( Angles a, Angles b )
	{
		return AlmostEqual( a.yaw, b.yaw ) && AlmostEqual( a.pitch, b.pitch ) && AlmostEqual( a.roll, b.roll );
	}

	/// <summary>
	/// Generate a bunch of rotations, and make sure they return trip from euler angles.
	/// </summary>
	[TestMethod]
	public void AnglesRandom()
	{
		SandboxSystem.SetRandomSeed( 123456 );

		for ( var i = 0; i < 10_000; ++i )
		{
			var srcRotation = Rotation.Random;
			var angles = srcRotation.Angles();
			var dstRotation = angles.ToRotation();

			Assert.IsTrue( AlmostEqual( srcRotation, dstRotation ) );
		}
	}

	[TestMethod]
	public void ParseAngles()
	{
		{
			Rotation r = Rotation.Parse( "5,3,2" );
			var angles = new Angles( 5, 3, 2 );

			Assert.IsTrue( AlmostEqual( r.Angles(), angles ) );
		}

		{
			Rotation r = Rotation.Parse( "5, 3, 2" );
			var angles = new Angles( 5, 3, 2 );

			Assert.IsTrue( AlmostEqual( r.Angles(), angles ) );
		}

		{
			Rotation r = Rotation.Parse( "[5,3,2]" );
			var angles = new Angles( 5, 3, 2 );

			Assert.IsTrue( AlmostEqual( r.Angles(), angles ) );
		}

		{
			Rotation r = Rotation.Parse( "[	5,	3,	2]	" );
			var angles = new Angles( 5, 3, 2 );

			Assert.IsTrue( AlmostEqual( r.Angles(), angles ) );
		}

		{
			Rotation r = Rotation.Parse( "[	5,\n\r   3,\n\r   2,\n\r		]	" );
			var angles = new Angles( 5, 3, 2 );

			Assert.IsTrue( AlmostEqual( r.Angles(), angles ) );
		}

	}

	/// <summary>
	/// Test converting to and from angles near +-90 pitch.
	/// </summary>
	[TestMethod]
	public void AnglesPoles()
	{
		// Steps in 1/512 degree units: fine within half a degree of the pole, 1/32 elsewhere
		const int fineStart = 512 * 179 / 2;
		const int fineEnd = 512 * 181 / 2;

		for ( var step = 87 * 512; step <= 100 * 512; step += step >= fineStart && step < fineEnd ? 1 : 16 )
		{
			var pitch = step / 512f;

			for ( var yaw = -180; yaw < 180; yaw += 1 )
			{
				for ( var sign = -1; sign <= 1; sign += 2 )
				{
					var srcRotation = new Angles( pitch * sign, yaw, 0f ).ToRotation();
					var angles = srcRotation.Angles();
					var dstRotation = angles.ToRotation();

					Assert.IsTrue( AlmostEqual( srcRotation, dstRotation ) );
				}
			}
		}
	}

	/// <summary>
	/// Pitches just short of +-90 shouldn't snap to the pole.
	/// </summary>
	[TestMethod]
	public void AnglesNearPolesKeepPitch()
	{
		foreach ( var pitch in new[] { 89.25f, 89.5f, 89.9f, -89.5f } )
		{
			foreach ( var yaw in new[] { -120f, 0f, 30f } )
			{
				foreach ( var roll in new[] { 0f, 20f } )
				{
					var src = new Angles( pitch, yaw, roll ).ToRotation();
					var angles = src.Angles();
					var dst = angles.ToRotation();

					Assert.AreEqual( pitch, angles.pitch, 0.01f );
					Assert.IsTrue( src.Forward.Dot( dst.Forward ) >= MathF.Cos( 0.1f.DegreeToRadian() ) );
					Assert.IsTrue( src.Up.Dot( dst.Up ) >= MathF.Cos( 0.1f.DegreeToRadian() ) );
				}
			}
		}
	}

	/// <summary>
	/// Sweep pitch in fine steps through both poles with yaw and roll applied. The converted
	/// angles must keep the pitch right up to the pole (and the equivalent pitch past it) and
	/// reproduce the orientation closely enough that a single skipped step would be caught.
	/// This is the conversion cameras go through every frame (SceneCamera.Rotation.Angles()).
	/// </summary>
	[TestMethod]
	public void AnglesSweepThroughPolesStayContinuous()
	{
		const float stepDegrees = 0.002f;

		// Below the step size, so a sample reporting the neighbouring (or pole) pitch fails
		const float pitchTolerance = stepDegrees / 4f;

		// One step moves the axes by ~3.5e-5, round trip error must stay well under that
		var stepLength = stepDegrees.DegreeToRadian();
		var vectorTolerance = stepLength / 3f;

		foreach ( var sign in new[] { 1f, -1f } )
		{
			foreach ( var yaw in new[] { -120f, 35f } )
			{
				foreach ( var roll in new[] { 25f, -70f } )
				{
					Rotation? previous = null;

					// 88 -> 92 degrees in 0.002 degree steps
					for ( var step = 0; step <= 2000; step++ )
					{
						var magnitude = 88f + step * stepDegrees;
						var pitch = magnitude * sign;

						var src = new Angles( pitch, yaw, roll ).ToRotation();
						var angles = src.Angles();
						var dst = angles.ToRotation();

						// Past the pole the same orientation is expressed as 180 - pitch (with yaw / roll flipped)
						var expectedPitch = (magnitude <= 90f ? magnitude : 180f - magnitude) * sign;
						var context = $"pitch {pitch} yaw {yaw} roll {roll} -> {angles}";

						Assert.AreEqual( expectedPitch, angles.pitch, pitchTolerance, $"pitch {context}" );

						Assert.IsTrue( (src.Forward - dst.Forward).Length < vectorTolerance, $"forward {context} error {(src.Forward - dst.Forward).Length}" );
						Assert.IsTrue( (src.Left - dst.Left).Length < vectorTolerance, $"left {context} error {(src.Left - dst.Left).Length}" );
						Assert.IsTrue( (src.Up - dst.Up).Length < vectorTolerance, $"up {context} error {(src.Up - dst.Up).Length}" );

						if ( previous.HasValue )
						{
							// Consecutive outputs must move by one step, not jump
							var forwardMove = (previous.Value.Forward - dst.Forward).Length;
							var upMove = (previous.Value.Up - dst.Up).Length;

							Assert.IsTrue( forwardMove < stepLength + 2f * vectorTolerance, $"forward jump {context} moved {forwardMove}" );
							Assert.IsTrue( upMove < stepLength + 2f * vectorTolerance, $"up jump {context} moved {upMove}" );
						}

						previous = dst;
					}
				}
			}
		}
	}

	/// <summary>
	/// Test converting to and from tricky angles against other engines
	/// </summary>
	[TestMethod]
	public void AnglesParity()
	{
		// Unity poles but not normalized
		var list = new List<(Angles, Angles)>()
		{
			new( new( 90, 112, 19 ), new( 90, 93, 0 ) ),
			new( new( 90, 12, 180 ), new( 90, -168, 0 ) ),
			new( new( -90, 90, -60 ), new( -90, 30, 0 ) ),
		};

		foreach ( var a in list )
		{
			Console.WriteLine( $"{Rotation.From( a.Item1 ).Angles()}\t{a.Item2}" );
			Assert.IsTrue( AlmostEqual( Rotation.From( a.Item1 ).Angles(), a.Item2 ) );
		}
	}

	[TestMethod]
	public void Parse()
	{
		{
			Rotation r = Rotation.Parse( "1.1,2.1,3.1,4.1" );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Rotation r = Rotation.Parse( "1.1, 2.1, 3.1, 4.1" );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Rotation r = Rotation.Parse( "[1.1,2.1,3.1,4.1]" );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Rotation r = Rotation.Parse( "[	1.1,	2.1,	3.1,	4.1]	" );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Rotation r = Rotation.Parse( "[	1.1,\n\r   2.1,\n\r   3.1,\n\r		4.1\n\r		]	" );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}
	}

	[TestMethod]
	public void TryParse()
	{
		{
			Assert.IsTrue( Rotation.TryParse( "1.1,2.1,3.1,4.1", out var r ) );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Assert.IsTrue( Rotation.TryParse( "1.1, 2.1, 3.1, 4.1", out var r ) );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Assert.IsTrue( Rotation.TryParse( "[1.1,2.1,3.1,4.1]", out var r ) );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Assert.IsTrue( Rotation.TryParse( "[	1.1,	2.1,	3.1,	4.1]	", out var r ) );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Assert.IsTrue( Rotation.TryParse( "[	1.1,\n\r   2.1,\n\r   3.1,\n\r		4.1\n\r		]	", out var r ) );

			Assert.AreEqual( r.x, 1.1f );
			Assert.AreEqual( r.y, 2.1f );
			Assert.AreEqual( r.z, 3.1f );
			Assert.AreEqual( r.w, 4.1f );
		}

		{
			Assert.IsFalse( Rotation.TryParse( "1", out _ ) );
			Assert.IsFalse( Rotation.TryParse( "abcdef", out _ ) );
			Assert.IsFalse( Rotation.TryParse( "1.1, 2.2", out _ ) );
		}
	}

	[TestMethod]
	public void ClosestAxisPicksTheMostAlignedAxis()
	{
		var rotation = Rotation.FromYaw( 90 );
		Assert.AreEqual( rotation.Up, rotation.ClosestAxis( new Vector3( 0.1f, 0.2f, 1 ) ) );
		Assert.AreEqual( -rotation.Forward, rotation.ClosestAxis( -rotation.Forward + rotation.Left * 0.3f ) );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void ClosestAxisDoesNotAllocate()
	{
		var rotation = Rotation.FromYaw( 90 );
		Allocations.AssertSettles( "Rotation.ClosestAxis", () =>
		{
			for ( int i = 0; i < 100; i++ ) _ = rotation.ClosestAxis( Vector3.Up );
		} );
	}
}
