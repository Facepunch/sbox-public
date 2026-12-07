using System;
using Sandbox;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class SnapshotWireTests
{
	/// <summary>
	/// Preserve packet timing and sub-frame pose age even on a long-running server.
	/// </summary>
	[TestMethod]
	[DataRow( 0.0, 0.0 )]
	[DataRow( 0.016666667, 0.016666667 )]
	[DataRow( 12345678.123456, 0.019999 )]
	[DataRow( 34560000.75, 0.75 )]
	public void PacketAndStepTimesRoundTrip( double sent, double age )
	{
		var time = SnapshotWire.UnpackTime( SnapshotWire.PackTime( sent, sent - age ) );
		Assert.AreEqual( sent, time.Sent, 0.000001 );
		Assert.AreEqual( age, time.StepAge, 0.000008 );
	}

	[TestMethod]
	[DataRow( 0u, 1 )]
	[DataRow( 127u, 1 )]
	[DataRow( 128u, 2 )]
	[DataRow( 16383u, 2 )]
	[DataRow( 16384u, 3 )]
	[DataRow( (1u << 21) - 1, 3 )]
	[DataRow( 1u << 21, 4 )]
	[DataRow( (1u << 28) - 1, 4 )]
	[DataRow( 1u << 28, 5 )]
	[DataRow( uint.MaxValue, 5 )]
	public void VarUIntRoundTrips( uint value, int size )
	{
		var writer = ByteStream.Create( 16 );
		SnapshotWire.WriteVarUInt( ref writer, value );

		Assert.AreEqual( size, writer.Length );
		Assert.AreEqual( size, SnapshotWire.VarUIntSize( value ) );

		using var reader = ByteStream.CreateReader( writer.ToSpan() );
		var copy = reader;
		Assert.AreEqual( value, SnapshotWire.ReadVarUInt( ref copy ) );
		writer.Dispose();
	}

	[TestMethod]
	public void VarUIntTooLongThrows()
	{
		Assert.ThrowsException<System.IO.InvalidDataException>( () =>
		{
			using var reader = ByteStream.CreateReader( [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01] );
			var copy = reader;
			SnapshotWire.ReadVarUInt( ref copy );
		} );
	}

	static float MaxAbs( Vector3 v ) => MathF.Max( MathF.Max( MathF.Abs( v.x ), MathF.Abs( v.y ) ), MathF.Abs( v.z ) );

	static Vector3 RoundTripPosition( Vector3 value, out int size, float worldScale = 1 )
	{
		Span<byte> buffer = stackalloc byte[SnapshotWire.MaxPositionSize];
		size = SnapshotWire.WritePosition( buffer, value, worldScale );
		return SnapshotWire.ReadPosition( buffer[..size] );
	}

	[TestMethod]
	public void PositionsAreWithinHalfAStep()
	{
		var random = new Random( 1 );
		const float limit = ((1 << 20) - 1) / 32f;

		Vector3[] edges = [default, new( limit, -limit, limit ), new( -limit, limit, -limit ), new( 1f / 64, -1f / 64, 0.5f ), new( -0f, 0, 0 )];

		foreach ( var value in edges )
		{
			var back = RoundTripPosition( value, out var size );
			Assert.IsTrue( size <= 9, $"{value} took {size} bytes" );
			Assert.IsTrue( MaxAbs( back - value ) <= 1f / 64 + 1e-3f, $"{value} came back as {back}" );
		}

		for ( var i = 0; i < 10000; i++ )
		{
			var value = new Vector3( random.Float( -limit, limit ), random.Float( -limit, limit ), random.Float( -limit, limit ) );
			var back = RoundTripPosition( value, out _ );
			Assert.IsTrue( MaxAbs( back - value ) <= 1f / 64 + 1e-3f, $"{value} came back as {back}" );
		}

		// Small numbers are one byte an axis
		RoundTripPosition( new Vector3( 1, -1, 0 ), out var small );
		Assert.AreEqual( 3, small );
	}

	[TestMethod]
	[DataRow( 32768f, 0f, 0f )]
	[DataRow( 0f, -100000f, 0f )]
	[DataRow( float.NaN, 0f, 0f )]
	[DataRow( 0f, 0f, float.PositiveInfinity )]
	public void PositionsOutOfRangeGoAsFloats( float x, float y, float z )
	{
		var value = new Vector3( x, y, z );
		var back = RoundTripPosition( value, out var size );

		Assert.AreEqual( SnapshotWire.MaxPositionSize, size );
		Assert.IsTrue( back.x.Equals( value.x ) && back.y.Equals( value.y ) && back.z.Equals( value.z ), $"{value} came back as {back}" );
	}

	[TestMethod]
	public void PositionsUnderAScaledParentGoAsFloats()
	{
		var value = new Vector3( 1.01f, 2, 3 );
		var back = RoundTripPosition( value, out var size, worldScale: 2 );

		Assert.AreEqual( SnapshotWire.MaxPositionSize, size );
		Assert.AreEqual( value, back );
	}

	static Rotation RoundTripRotation( Rotation value, out int size )
	{
		Span<byte> buffer = stackalloc byte[SnapshotWire.MaxRotationSize];
		size = SnapshotWire.WriteRotation( buffer, value );
		return SnapshotWire.ReadRotation( buffer[..size] );
	}

	// In doubles from the chord between them, an acos of floats can't tell apart angles this small
	static float DegreesBetween( Rotation a, Rotation b )
	{
		double[] p = [a._quat.X, a._quat.Y, a._quat.Z, a._quat.W];
		double[] q = [b._quat.X, b._quat.Y, b._quat.Z, b._quat.W];

		double pl = 0, ql = 0, dot = 0;
		for ( var i = 0; i < 4; i++ )
		{
			pl += p[i] * p[i];
			ql += q[i] * q[i];
			dot += p[i] * q[i];
		}

		var sign = dot < 0 ? -1 : 1;
		double chord = 0;
		for ( var i = 0; i < 4; i++ )
		{
			var d = p[i] / Math.Sqrt( pl ) - sign * q[i] / Math.Sqrt( ql );
			chord += d * d;
		}

		return (float)(4 * Math.Asin( Math.Sqrt( chord ) / 2 ) * (180 / Math.PI));
	}

	[TestMethod]
	public void RotationsAreWithinAHundredthOfADegree()
	{
		const float s = 0.70710678f;

		// Two components tie for largest at 1/sqrt(2), and the others sit at the edge of their range
		Rotation[] edges =
		[
			Rotation.Identity,
			new( 0, 0, 0, -1 ),
			Rotation.FromYaw( 90 ),
			Rotation.FromYaw( -90 ),
			Rotation.FromPitch( 90 ),
			Rotation.FromRoll( 180 ),
			new( s, 0, 0, s ),
			new( -s, 0, 0, s ),
			new( 0, s, -s, 0 ),
			new( 0.5f, 0.5f, 0.5f, 0.5f ),
			new( -0.5f, 0.5f, -0.5f, 0.5f ),
			new( s + 1e-4f, s - 1e-4f, 0, 0 ),
			new( 2, 0, 0, 2 ),
		];

		foreach ( var value in edges )
		{
			var back = RoundTripRotation( value, out var size );
			Assert.AreEqual( 6, size );
			Assert.IsTrue( DegreesBetween( value, back ) < 0.01f, $"{value} came back {DegreesBetween( value, back )} degrees off" );
		}

		var random = new Random( 2 );

		for ( var i = 0; i < 10000; i++ )
		{
			var value = new Rotation( random.Float( -1, 1 ), random.Float( -1, 1 ), random.Float( -1, 1 ), random.Float( -1, 1 ) ).Normal;
			var back = RoundTripRotation( value, out _ );
			Assert.IsTrue( DegreesBetween( value, back ) < 0.01f, $"{value} came back {DegreesBetween( value, back )} degrees off" );
		}
	}

	[TestMethod]
	public void IdentityIsExact()
	{
		Assert.AreEqual( Rotation.Identity, RoundTripRotation( Rotation.Identity, out _ ) );
	}

	[TestMethod]
	public void RotationsThatAreNotFiniteGoAsFloats()
	{
		Rotation[] values = [new( float.NaN, 0, 0, 1 ), new( 0, 0, 0, 0 ), new( float.PositiveInfinity, 0, 0, 1 )];

		foreach ( var value in values )
		{
			var back = RoundTripRotation( value, out var size );
			Assert.AreEqual( SnapshotWire.MaxRotationSize, size );
			Assert.IsTrue( back._quat.Equals( value._quat ), $"{value} came back as {back}" );
		}
	}

	static Vector3 RoundTripHalf( Vector3 value, out int size )
	{
		var writer = ByteStream.Create( 16 );
		SnapshotWire.WriteHalfVector3( ref writer, value );
		size = writer.Length;

		using var reader = ByteStream.CreateReader( writer.ToSpan() );
		var copy = reader;
		var back = SnapshotWire.ReadHalfVector3( ref copy );
		writer.Dispose();
		return back;
	}

	[TestMethod]
	public void HalfVectorsKeepThreeSignificantDigits()
	{
		var random = new Random( 3 );

		for ( var i = 0; i < 1000; i++ )
		{
			var value = new Vector3( random.Float( -5000, 5000 ), random.Float( -5000, 5000 ), random.Float( -5000, 5000 ) );
			var back = RoundTripHalf( value, out var size );

			Assert.AreEqual( 6, size );
			Assert.IsTrue( MaxAbs( back - value ) <= MathF.Max( MaxAbs( value ), 1 ) / 1024, $"{value} came back as {back}" );
		}
	}

	[TestMethod]
	[DataRow( 70000f )]
	[DataRow( float.NaN )]
	public void HalfVectorsOutOfRangeGoAsFloats( float x )
	{
		var value = new Vector3( x, 1, 2 );
		var back = RoundTripHalf( value, out var size );

		Assert.AreEqual( 12, size );
		Assert.IsTrue( back.x.Equals( value.x ) && back.y == 1 && back.z == 2, $"{value} came back as {back}" );
	}
}
