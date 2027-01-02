namespace SceneTests.Components;

/// <summary>
/// Swimming immersion follows the waves and the volume's bottom.
/// </summary>
[TestClass]
public class WaterWaveTests
{
	/// <summary>
	/// The discovery trigger's full crest envelope does not overstate swimming immersion.
	/// Inclined water, reversed character direction and the volume's bottom use the same fraction.
	/// </summary>
	[TestMethod]
	public void ImmersionUsesWaveSurfaceAndVolumeBottom()
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = Scene.CreateEditorScene();
		using var scope = scene.Push();
		try
		{
			var water = scene.CreateObject().Components.Create<WaterBody>();
			water.Depth = 20;
			water.WorldTransform = new Transform( new Vector3( 30, 40, 50 ), Rotation.From( 20, 30, 10 ), new Vector3( -2, 3, -4 ) );
			var foot = water.FromSurface( new Vector3( 0, 0, -20 ) );
			var head = water.FromSurface( new Vector3( 20, 0, 20 ) );
			Assert.AreEqual( 0.5f, water.SubmergedFraction( foot, head ), 0.0001f );
			Assert.AreEqual( 0.5f, water.SubmergedFraction( head, foot ), 0.0001f );
			Assert.AreEqual( 0.5f, water.SubmergedFraction( water.FromSurface( new Vector3( 0, 0, -100 ) ), water.FromSurface( new Vector3( 0, 0, -60 ) ) ), 0.0001f );
			water.Waves = true;
			water.WaveHeight = 40;
			water.WaveSpeed = 0;
			var point = new Vector2( 30, -20 );
			float height = water.SampleHeight( point );
			foot = water.FromSurface( new Vector3( point.x, point.y, height - 10 ) );
			head = water.FromSurface( new Vector3( point.x, point.y, height + 10 ) );
			Assert.AreEqual( 0.5f, water.SubmergedFraction( foot, head ), 0.0001f );
			Assert.AreEqual( 0f, water.SubmergedFraction( head, head + water.WorldRotation.Up * 10 ), 0.0001f );
			scene.EditorTick( 1, 1f / 60 );
			var trigger = scene.GetAll<BoxCollider>().Single();
			Assert.AreEqual( 40f, trigger.Center.z + trigger.Scale.z * 0.5f, 0.0001f );
			Assert.AreEqual( -80f, trigger.Center.z - trigger.Scale.z * 0.5f, 0.0001f );
			Assert.AreEqual( water, WaterBody.FromCollider( trigger ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Adjacent coplanar water bodies with matching wave settings agree on wave height and world normal
	/// at shared world points, including across different origins, yaw rotations, tilted planes and large coordinates.
	/// </summary>
	[TestMethod]
	public void AdjacentVolumesShareWorldAlignedWaveHeightAndNormal()
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = Scene.CreateEditorScene();
		using var scope = scene.Push();
		try
		{
			WaterBody Make( Vector3 position, Rotation rotation, Vector2 size )
			{
				var wb = scene.CreateObject().Components.Create<WaterBody>();
				wb.WorldPosition = position;
				wb.WorldRotation = rotation;
				wb.Size = size;
				wb.Waves = true;
				wb.WaveHeight = 20;
				wb.WaveLength = 300;
				wb.WaveWidth = 300;
				wb.WaveSteepness = 0.7f;
				wb.WaveSpeed = 0;
				wb.WaveDirection = 35;
				return wb;
			}

			var north = Make( new Vector3( 3600, 0, 240 ), Rotation.Identity, new Vector2( 800, 2000 ) );
			var east = Make( new Vector3( 3000, 600, 240 ), Rotation.Identity, new Vector2( 400, 800 ) );
			var rotated = Make( new Vector3( 2400, 600, 240 ), Rotation.FromYaw( 90 ), new Vector2( 800, 800 ) );

			// Shared seam point between translated bodies
			var seamAB = new Vector3( 3200, 600, 240 );
			var localA = north.ToSurface( seamAB );
			var localB = east.ToSurface( seamAB );
			float hA = north.SampleSurface( new Vector2( localA.x, localA.y ), out var nA );
			float hB = east.SampleSurface( new Vector2( localB.x, localB.y ), out var nB );
			Assert.AreEqual( hA, hB, 0.001f, $"Translated adjacent bodies disagreed on wave height: {hA} vs {hB}" );
			Assert.IsTrue( nA.Distance( nB ) < 0.001f, $"Translated adjacent bodies disagreed on wave normal: {nA} vs {nB}" );

			// Shared seam point between bodies with different yaw rotations
			var seamBC = new Vector3( 2800, 600, 240 );
			var localB2 = east.ToSurface( seamBC );
			var localC = rotated.ToSurface( seamBC );
			float hB2 = east.SampleSurface( new Vector2( localB2.x, localB2.y ), out var nB2 );
			float hC = rotated.SampleSurface( new Vector2( localC.x, localC.y ), out var nC );
			Assert.AreEqual( hB2, hC, 0.001f, $"Yaw-rotated adjacent bodies disagreed on wave height: {hB2} vs {hC}" );
			Assert.IsTrue( nB2.Distance( nC ) < 0.001f, $"Yaw-rotated adjacent bodies disagreed on wave normal: {nB2} vs {nC}" );

			// Large world coordinates still wrap origin phase accurately in double precision
			var farA = Make( new Vector3( 500000, -300000, 240 ), Rotation.Identity, new Vector2( 800, 800 ) );
			var farB = Make( new Vector3( 500800, -300000, 240 ), Rotation.FromYaw( -47 ), new Vector2( 800, 800 ) );
			var farSeam = new Vector3( 500400, -299850, 240 );
			var farLocalA = farA.ToSurface( farSeam );
			var farLocalB = farB.ToSurface( farSeam );
			float hFarA = farA.SampleSurface( new Vector2( farLocalA.x, farLocalA.y ), out var nFarA );
			float hFarB = farB.SampleSurface( new Vector2( farLocalB.x, farLocalB.y ), out var nFarB );
			Assert.AreEqual( hFarA, hFarB, 0.002f, $"Distant adjacent bodies disagreed on wave height: {hFarA} vs {hFarB}" );
			Assert.IsTrue( nFarA.Distance( nFarB ) < 0.002f, $"Distant adjacent bodies disagreed on wave normal: {nFarA} vs {nFarB}" );

			// Coplanar tilted bodies with different yaw around their shared normal
			var tilt = Rotation.From( 20, 15, 0 );
			var tiltOrigin = new Vector3( 100, 200, 300 );
			var tiltA = Make( tiltOrigin, tilt, new Vector2( 400, 400 ) );
			var tiltB = Make( tiltOrigin + tilt.Forward * 400, Rotation.FromAxis( tilt.Up, 63 ) * tilt, new Vector2( 400, 400 ) );
			var tiltSeam = tiltOrigin + tilt.Forward * 200 + tilt.Left * 75;
			var tLocalA = tiltA.ToSurface( tiltSeam );
			var tLocalB = tiltB.ToSurface( tiltSeam );
			float hTiltA = tiltA.SampleSurface( new Vector2( tLocalA.x, tLocalA.y ), out var nTiltA );
			float hTiltB = tiltB.SampleSurface( new Vector2( tLocalB.x, tLocalB.y ), out var nTiltB );
			Assert.AreEqual( hTiltA, hTiltB, 0.001f, $"Tilted coplanar bodies disagreed on wave height: {hTiltA} vs {hTiltB}" );
			Assert.IsTrue( nTiltA.Distance( nTiltB ) < 0.001f, $"Tilted coplanar bodies disagreed on wave normal: {nTiltA} vs {nTiltB}" );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
