using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

namespace PhysicsTests;

/// <summary>
/// What a test saw, checked against the file in <c>Data/NativeGoldens/physics</c> named after it. The files were recorded
/// from the native physics world that <see cref="Box3dWorld"/> replaced. After an intended change to Box3D, run the test
/// with the environment variable <c>SBOX_RECORD_PHYSICS=1</c> to write them again, and look over what changed.
/// </summary>
internal sealed class PhysicsRecording
{
	static readonly bool IsRecording = Environment.GetEnvironmentVariable( "SBOX_RECORD_PHYSICS" ) == "1";

	readonly List<(string Line, string[] Others)> _lines = [];

	/// <summary>
	/// When there's more than one right answer, <paramref name="others"/> are the ones that match the recording too.
	/// </summary>
	public void Add( string name, string text, IEnumerable<string> others = null )
		=> _lines.Add( ($"{name}\t{text}", others?.Select( x => $"{name}\t{x}" ).Distinct().ToArray() ?? []) );

	public void Add( string name, params float[] values ) => Add( name, Format( values ) );
	public void Add( string name, Vector3 v ) => Add( name, v.x, v.y, v.z );
	public void Add( string name, bool v ) => Add( name, v ? 1f : 0f );

	public void Add( string name, PhysicsBody body )
	{
		var (position, velocity, spin, center, inertia, bounds) = (body.Position, body.Velocity, body.AngularVelocity, body.LocalMassCenter, body.Inertia, body.GetBounds());
		Add( name + " motion", position.x, position.y, position.z, velocity.x, velocity.y, velocity.z, spin.x, spin.y, spin.z );
		Add( name + " mass", body.Mass, body.Density, center.x, center.y, center.z, inertia.x, inertia.y, inertia.z );
		Add( name + " bounds", bounds.Mins.x, bounds.Mins.y, bounds.Mins.z, bounds.Maxs.x, bounds.Maxs.y, bounds.Maxs.z );
	}

	public void Add( string name, PhysicsTraceResult r, IEnumerable<PhysicsTraceResult> others = null ) => Add( name, Format( r ), others?.Select( Format ) );

	static string Format( PhysicsTraceResult r )
		=> Format( r.Hit ? 1 : 0, r.StartedSolid ? 1 : 0, r.Fraction, r.HitPosition.x, r.HitPosition.y, r.HitPosition.z, r.Normal.x, r.Normal.y, r.Normal.z );

	static string Format( params float[] values ) => string.Join( ' ', values.Select( x => x.ToString( "G7", CultureInfo.InvariantCulture ) ) );

	/// <summary>
	/// The shape's surface, however its triangles are ordered.
	/// </summary>
	public void AddTriangles( string name, PhysicsShape shape )
	{
		shape.Triangulate( out var positions, out var indices );
		var area = 0f;
		var center = Vector3.Zero;
		for ( int i = 0; i < indices.Length; i += 3 )
		{
			var (a, b, c) = (positions[indices[i]], positions[indices[i + 1]], positions[indices[i + 2]]);
			var size = Vector3.Cross( b - a, c - a ).Length * 0.5f;
			area += size;
			center += (a + b + c) / 3 * size;
		}
		Add( name + " triangles", indices.Length, area, center.x / area, center.y / area, center.z / area );
	}

	/// <summary>
	/// Everything must match the recording: numbers within the tolerance, which is relative above 1, and the rest exactly.
	/// </summary>
	public void Check( float tolerance = 0.001f, [CallerMemberName] string test = null, [CallerFilePath] string path = null )
	{
		var name = $"{Path.GetFileNameWithoutExtension( path )}.{test}.txt";
		if ( IsRecording )
		{
			var directory = Path.Combine( Path.GetDirectoryName( path ), "..", "Data", "NativeGoldens", "physics" );
			Directory.CreateDirectory( directory );
			File.WriteAllLines( Path.Combine( directory, name ), _lines.Select( x => x.Line ) );
			return;
		}

		var expected = File.ReadAllLines( Path.Combine( AppContext.BaseDirectory, "Data", "NativeGoldens", "physics", name ) );
		for ( int i = 0; i < Math.Min( expected.Length, _lines.Count ); i++ )
		{
			var (line, others) = _lines[i];
			Assert.IsTrue( Matches( expected[i], line, tolerance ) || others.Any( x => Matches( expected[i], x, tolerance ) ), $"{name}:{i + 1}\nexpected {expected[i]}\nactual   {line}" );
		}
		Assert.AreEqual( expected.Length, _lines.Count, name );
	}

	static bool Matches( string expected, string actual, float tolerance )
	{
		if ( expected == actual ) return true;
		if ( expected.Split( '\t' ) is not [var name, var values] || actual.Split( '\t' ) is not [var actualName, var actualValues] || name != actualName ) return false;

		var (a, b) = (values.Split( ' ' ), actualValues.Split( ' ' ));
		return a.Length == b.Length && a.Zip( b ).All( x => x.First == x.Second
			|| float.TryParse( x.First, CultureInfo.InvariantCulture, out var from ) && float.TryParse( x.Second, CultureInfo.InvariantCulture, out var to )
			&& MathF.Abs( from - to ) <= tolerance * MathF.Max( 1, MathF.Abs( from ) ) );
	}

	/// <summary>
	/// Run something in a new world.
	/// </summary>
	public void Run( Action<PhysicsWorld, PhysicsRecording> scenario )
	{
		var world = Box3dWorldTests.CreateWorld();
		try
		{
			scenario( world, this );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// Run something in a new world and check it against the test's recording.
	/// </summary>
	public static void Compare( Action<PhysicsWorld, PhysicsRecording> scenario, float tolerance = 0.001f, [CallerMemberName] string test = null, [CallerFilePath] string path = null )
	{
		var recording = new PhysicsRecording();
		recording.Run( scenario );
		recording.Check( tolerance, test, path );
	}
}
