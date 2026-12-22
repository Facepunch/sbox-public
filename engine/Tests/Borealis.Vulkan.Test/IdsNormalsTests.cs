using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Sandbox;
using System.IO;
using System.Threading;
using N = System.Numerics;

namespace BorealisVulkanTests;

/// <summary>
/// Normals from the visibility ids (<see cref="BackendDevice.IdsNormals"/>; docs/reference/borealis-gpu-driven.md, "Normals
/// from the ids"): each pixel's triangle found from its id, as a ray cast on the CPU finds it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class IdsNormalsTests : RenderGpuTest
{
	const int Width = 320, Height = 200;

	/// <summary>
	/// Instances of one box in one aggregate, each turned its own way, share their vertex bits: each pixel's normal is still
	/// its own instance's face's, as a ray from the camera through the pixel meets it, and almost every pixel inside a face has
	/// one. Pixels on no box have none.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 4 )]
	public void EachPixelGetsItsInstancesFace( int samples )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true, IdsNormals = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );

		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );
		if ( backend.MeshletStore is null ) Missing.Content( "meshopt isn't built" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Ids normals test" );

			var (world, view, placed, box) = BoxScene( backend );

			IdsNormalsLayer layer = null;
			byte[] Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				layer ??= system.Layers.OfType<IdsNormalsLayer>().First();
				if ( layer.LastResolved is null ) return null;
				var (texture, layout) = BackendDevice.Unwrap( layer.LastResolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( layer.LastResolved, ImageLayout.CopySource );
				return pixels;
			}

			// The box's meshlets and first-corner table built and published
			byte[] normals = null;
			for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore is { Pending: > 0 }); i++ )
			{
				normals = Frame();
				if ( backend.MeshletStore is { Pending: > 0 } ) Thread.Sleep( 10 );
			}

			normals = Frame();
			Assert.IsNotNull( normals, "the layer resolved the ids" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );

			// What a ray through each pixel's centre meets: the instance, the face and its normal
			N.Matrix4x4.Invert( view.WorldToProjection, out var clipToWorld );
			var hits = new (int Instance, int Face, Vector3 Normal)[Width * Height];
			for ( int y = 0; y < Height; y++ )
			{
				for ( int x = 0; x < Width; x++ )
				{
					var ndc = new N.Vector2( (x + 0.5f) / Width * 2 - 1, 1 - (y + 0.5f) / Height * 2 );
					var near = N.Vector4.Transform( new N.Vector4( ndc, 1, 1 ), clipToWorld );
					var far = N.Vector4.Transform( new N.Vector4( ndc, 0.01f, 1 ), clipToWorld );
					var origin = new Vector3( near.X, near.Y, near.Z ) / near.W;
					var direction = new Vector3( far.X, far.Y, far.Z ) / far.W - origin;
					hits[y * Width + x] = Cast( placed, box, origin, direction );
				}
			}

			var (inside, found, wrong, outside, stray) = (0, 0, 0, 0, 0);
			var firstWrong = new List<string>();
			for ( int y = 1; y < Height - 1; y++ )
			{
				for ( int x = 1; x < Width - 1; x++ )
				{
					var at = y * Width + x;
					var hit = hits[at];
					var n = new Vector3( (float)BitConverter.ToHalf( normals, at * 8 ), (float)BitConverter.ToHalf( normals, at * 8 + 2 ), (float)BitConverter.ToHalf( normals, at * 8 + 4 ) );
					var has = (float)BitConverter.ToHalf( normals, at * 8 + 6 ) > 0;
					// Inside a face, or off every box: its neighbours meet the same (sample 0 isn't the pixel's centre with MSAA)
					var edge = false;
					foreach ( var neighbour in (int[])[at - 1, at + 1, at - Width, at + Width] ) edge |= hits[neighbour].Instance != hit.Instance || hits[neighbour].Face != hit.Face;
					if ( edge ) continue;

					if ( hit.Instance < 0 )
					{
						outside++;
						if ( has ) stray++;
						continue;
					}

					inside++;
					if ( !has ) continue;
					found++;
					if ( Vector3.Dot( n, hit.Normal ) < 0.999f )
					{
						wrong++;
						if ( firstWrong.Count < 6 ) firstWrong.Add( $"({x},{y}) {n} against {hit.Normal}" );
					}
				}
			}

			Assert.IsTrue( inside > 2000, $"the boxes cover the frame ({inside} pixels inside faces)" );
			Assert.AreEqual( 0, wrong, $"each pixel's normal is its own instance's face's: {string.Join( ", ", firstWrong )}" );
			Assert.IsTrue( found >= inside * 0.99, $"almost every pixel inside a face has one ({found} of {inside})" );
			Assert.AreEqual( 0, stray, $"pixels on no box have none ({stray} of {outside})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Object motion from the ids (<see cref="IdsNormalsLayer.LastMotion"/>): a turned box slid since last frame has the slide back
	/// at every pixel, one that stayed has zeros with its object known, and the sky has none.
	/// </summary>
	[TestMethod]
	public void MovedBoxesGetTheirOwnMotion()
	{
		MeshObject slider = null;
		WithMotion( backend =>
		{
			var model = backend.LoadModel( "models/dev/box.vmdl" );
			if ( model is null ) Missing.Content( "models/dev/box.vmdl isn't built" );
			var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( "Object motion box", new Color( 0.6f, 0.6f, 0.6f ) ) };
			var mesh = new RenderMesh( model.Geometry, model.Bounds, [[draw]] );
			var scale = 90 / MathF.Max( MathF.Max( model.Bounds.Size.x, model.Bounds.Size.y ), model.Bounds.Size.z );

			// Left of the view (+y) and right of it
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Add( slider = new MeshObject( mesh, new Transform( new Vector3( 0, 120, 0 ), Rotation.From( 10, 25, 0 ), scale ) ) );
			world.Add( new MeshObject( mesh, new Transform( new Vector3( 0, -120, 0 ), Rotation.From( 20, 40, 10 ), scale ) ) );
			var view = new RenderView { Name = "Object motion test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -480, 0, 120 );
			view.Rotation = Rotation.LookAt( new Vector3( 480, 0, -120 ).Normal );
			return (world, view);
		}, frame =>
		{
			var slide = new Vector3( 0, 6, 0 );
			slider.Transform = slider.Transform.WithPosition( slider.Transform.Position + slide );
			var texels = Texels( frame() );
			var slid = texels.Where( t => t.Known && t.X < Width / 2 ).ToArray();
			var stayed = texels.Where( t => t.Known && t.X >= Width / 2 ).ToArray();

			Assert.IsTrue( slid.Length > 1000 && stayed.Length > 1000, $"the boxes cover their halves ({slid.Length}, {stayed.Length})" );
			Assert.IsTrue( slid.All( t => (t.Motion + slide).Length < 0.05f ), "the slid box's pixels move by the slide back" );
			Assert.IsTrue( stayed.All( t => t.Motion.Length < 1e-3f ), "the still box's pixels don't move" );
			Assert.IsTrue( texels.All( t => t.Known || t.Motion == Vector3.Zero ), "the sky has no motion" );
		} );
	}

	/// <summary>
	/// Skinned object motion from the ids, from each pixel's first vertex's bones this frame and last: the citizen's turned
	/// skeleton slid as a whole gives every pixel the slide back (one-weight meshes posed in the vertex shader, many-weight ones
	/// through the vertex cache); then only its head bone nudged moves only pixels near its top, each by up to the nudge back.
	/// </summary>
	[TestMethod]
	public void SkinnedBonesGetTheirOwnMotion()
	{
		RenderMesh mesh = null;
		MeshObject citizen = null;
		Transform[] bindPose = null;
		var pose = new Transform( Vector3.Zero, Rotation.FromYaw( 30 ) );
		WithMotion( backend =>
		{
			mesh = backend.LoadModel( "models/citizen/citizen.vmdl" );
			if ( mesh is null ) Missing.Content( "models/citizen/citizen.vmdl isn't built" );
			bindPose = mesh.BindPose.Select( SkinningTests.ToTransform ).ToArray();
			citizen = new MeshObject( mesh, Transform.Zero ) { LocalBounds = new BBox( mesh.Bounds.Mins - 200, mesh.Bounds.Maxs + 200 ) };
			citizen.SetBones( bindPose.Select( b => pose.ToWorld( b ) ).ToArray() );

			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Add( citizen );
			var view = new RenderView { Name = "Skinned motion test", FieldOfView = 50, ZNear = 4, ZFar = 2000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Rotation = Rotation.From( 10, 180, 0 );
			view.Position = mesh.Bounds.Center - view.Rotation.Forward * mesh.Bounds.Size.Length * 1.3f;
			return (world, view);
		}, frame =>
		{
			var slide = new Vector3( 0, 3, 1 );
			var bones = bindPose.Select( b => pose.WithPosition( slide ).ToWorld( b ) ).ToArray();
			citizen.SetBones( bones );
			var texels = Texels( frame() ).Where( t => t.Known ).ToArray();
			Assert.IsTrue( texels.Length > 2000, $"the citizen's pixels know their motion ({texels.Length})" );
			Assert.IsTrue( texels.All( t => (t.Motion + slide).Length < 0.05f ), "each moved by the slide back" );

			// The highest bones the skins weight, at the head: a wrong bone index would move the wrong pixels. Several sit level
			// there, and which is higher by a hair depends on the compile (some have few vertices), so each is nudged from a
			// settled frame and the one that moves the most pixels is checked
			var weighted = Enumerable.Range( 0, mesh.ModelMeshCount ).Select( m => mesh.SkinFor( m ) ).Where( s => s is not null ).SelectMany( s => s.MasterBones ).Distinct().ToArray();
			var highest = weighted.Max( b => bindPose[b].Position.z );
			var nudge = new Vector3( 0, 4, 0 );
			(int X, int Y, Vector3 Motion, bool Known)[] moved = null;
			foreach ( var head in weighted.Where( b => bindPose[b].Position.z > highest - 0.5f ).Order() )
			{
				citizen.SetBones( bones );
				frame();
				var nudged = (Transform[])bones.Clone();
				nudged[head] = nudged[head].WithPosition( nudged[head].Position + nudge );
				citizen.SetBones( nudged );
				var known = Texels( frame() ).Where( t => t.Known ).ToArray();
				var moving = known.Where( t => t.Motion.Length >= 0.05f ).ToArray();
				if ( moved is null || moving.Length > moved.Length ) (texels, moved) = (known, moving);
			}

			var (top, bottom) = (texels.Min( t => t.Y ), texels.Max( t => t.Y ));
			bool Nudged( Vector3 m )
			{
				var along = -Vector3.Dot( m, nudge ) / nudge.LengthSquared;
				return along is >= 0 and <= 1.01f && (m + nudge * along).Length < 0.05f;
			}

			Assert.IsTrue( moved.Length >= 20 && moved.Length * 2 < texels.Length, $"the head's pixels move and the rest stay ({moved.Length} of {texels.Length})" );
			Assert.IsTrue( moved.All( t => Nudged( t.Motion ) ), "each moved back along the nudge by its weight" );
			Assert.IsTrue( moved.Average( t => t.Y ) < top + (bottom - top) * 0.3f, $"the moved pixels are near the top (rows {top} to {bottom})" );
		} );
	}

	/// <summary>
	/// Object motion is the motion of the surface that won depth: a box slid since last frame behind a still box that draws its
	/// depth without ids (an opaque custom object, drawn after the GPU-driven call's ids, as terrain is, wins depth without
	/// writing one) has the slide only where it shows. The still box's pixels have none, inside and, multisampled, at
	/// its silhouette, where a pixel's motion is its sample 0's surface's (read per sample): the slide or nothing.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 4 )]
	public void MotionIsTheSurfaceThatWonDepth( int samples )
	{
		MeshObject slider = null;
		WithMotion( backend =>
		{
			// SampleReadback writes its compute shader into the test directory at runtime.
			backend.Passes.UseOffline = false;
			var model = backend.LoadModel( "models/dev/box.vmdl" );
			if ( model is null ) Missing.Content( "models/dev/box.vmdl isn't built" );
			var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount );
			var grey = new RenderMesh( model.Geometry, model.Bounds, [[draw with { Material = backend.CreateMaterial( "Moving background", new Color( 0.5f, 0.5f, 0.5f ) ) }]] );
			var red = new RenderMesh( model.Geometry, model.Bounds, [[draw with { Material = backend.CreateMaterial( "Depth-only foreground", new Color( 1, 0, 0 ) ) }]] );
			var scale = 90 / MathF.Max( MathF.Max( model.Bounds.Size.x, model.Bounds.Size.y ), model.Bounds.Size.z );

			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = new Color( 1, 1, 1, 1 );
			// A wide box far back, and a still one in front of its middle
			world.Add( slider = new MeshObject( grey, new Transform( new Vector3( 300, 0, 0 ), Rotation.Identity, new Vector3( scale, scale * 4, scale * 2 ) ) ) );
			world.Add( new DepthBox( red ) { Transform = new Transform( new Vector3( 0, 0, 0 ), Rotation.From( 10, 25, 0 ), scale ), LocalBounds = model.Bounds, IsOpaque = true } );
			var view = new RenderView { Name = "Object motion ownership test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 0 );
			view.Rotation = Rotation.LookAt( Vector3.Forward );
			return (world, view);
		}, frame =>
		{
			var slide = new Vector3( 0, 2, 0 );
			slider.Transform = slider.Transform.WithPosition( slider.Transform.Position + slide );
			var (motion, colour, sampled) = frame();
			var texels = Texels( motion );
			// RGBA16F colour: the still box is red, the background grey; a silhouette pixel is between
			(float R, float G) Colour( int i ) => ((float)BitConverter.ToHalf( colour, i * 8 ), (float)BitConverter.ToHalf( colour, i * 8 + 2 ));
			bool Slid( Vector3 m ) => (m + slide).Length < 0.05f;
			var red = texels.Where( ( t, i ) => Colour( i ) is { R: > 0.05f } c && c.G < c.R * 0.02f ).ToArray();
			var grey = texels.Where( ( t, i ) => Colour( i ) is { G: > 0.05f } c && MathF.Abs( c.R - c.G ) < c.G * 0.02f ).ToArray();
			var edge = texels.Where( ( t, i ) => Colour( i ) is { R: > 0.05f } c && c.G >= c.R * 0.02f && MathF.Abs( c.R - c.G ) >= c.G * 0.02f ).ToArray();

			Assert.IsTrue( red.Length > 1000 && grey.Length > 1000, $"both boxes show ({red.Length} red, {grey.Length} grey)" );
			Assert.IsTrue( grey.Count( t => Slid( t.Motion ) ) > grey.Length * 9 / 10, $"the background moves by the slide back where it shows ({grey.Count( t => Slid( t.Motion ) )} of {grey.Length})" );
			Assert.AreEqual( 0, red.Count( t => t.Motion != Vector3.Zero ), "the still box in front has no motion of the background's" );
			Assert.IsTrue( samples == 1 || edge.Length > 20, $"multisampled, the still box has a silhouette between the two ({edge.Length} pixels)" );

			// Each silhouette pixel's motion is its sample 0's surface's: none where the still box covers sample 0, the slide
			// where the background does, and silhouettes of both kinds
			SampleReadback.Sample SampleZero( (int X, int Y, Vector3 Motion, bool Known) t ) => sampled[(t.Y * Width + t.X) * samples];
			var ownedByRed = edge.Where( t => SampleZero( t ) is { R: > 0.05f } c && c.G < c.R * 0.02f ).ToArray();
			var ownedByGrey = edge.Where( t => SampleZero( t ) is { G: > 0.05f } c && MathF.Abs( c.R - c.G ) < c.G * 0.02f ).ToArray();
			Assert.AreEqual( 0, ownedByRed.Count( t => t.Motion != Vector3.Zero ), "silhouette pixels whose sample 0 is the still box have no motion" );
			Assert.AreEqual( 0, ownedByGrey.Count( t => !Slid( t.Motion ) ), "silhouette pixels whose sample 0 is the background have its slide" );
			Assert.IsTrue( samples == 1 || ownedByRed.Length > 5 && ownedByGrey.Length > 5, $"silhouette pixels of both ({ownedByRed.Length} the still box's, {ownedByGrey.Length} the background's)" );
		}, samples, readSamples: true );
	}

	/// <summary>
	/// A frame nothing reads motion in (<see cref="RenderView.ObjectMotion"/> off) records no object motion work: no resolve,
	/// no target, ids as they are without it (one word, each call's own). Once the view reads motion its object motion is
	/// resolved within a couple of frames, and a couple of frames after it stops the frame is as it was. With
	/// <c>-ids-normals</c> and no reader, only the normals are resolved.
	/// </summary>
	[TestMethod]
	public void FramesWithoutAMotionReaderResolveNoMotion()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		foreach ( var idsNormals in (bool[])[false, true] )
		{
			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true, IdsNormals = idsNormals };
			GpuDrivenTests.RequireGpuDrivenDepth( backend );
			GpuDrivenTests.RequireCountedDraws( backend );
			if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

			var previousHost = RenderHost.Current;
			RenderHost.Current = new BackendRenderHost( backend );
			try
			{
				using var system = new RenderSystem { ParallelRecording = false };
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "No motion reader test" );
				var (world, view, _, _) = BoxScene( backend );
				var layer = system.Layers.OfType<IdsNormalsLayer>().First();
				void Frames( int count )
				{
					for ( int i = 0; i < count; i++ )
					{
						backend.BeginFrame();
						RenderHost.Current.NextFrame();
						system.Render( world, view, target );
						Device.WaitIdle();
					}
				}

				void NoMotionWork( string when )
				{
					Assert.IsNull( layer.LastMotion, $"{when}: no object motion target" );
					Assert.IsNull( system.ObjectMotion, $"{when}: no object motion for the engine's stages" );
					Assert.IsFalse( backend.ObjectMotionIds, $"{when}: the views' ids aren't kept for object motion" );
					Assert.AreEqual( idsNormals, backend.ExistingVisibility( system.MainPass )?.Whole ?? false, $"{when}: the ids are each call's own without -ids-normals" );
					Assert.AreEqual( idsNormals ? Format.RG32Uint : Format.R32Uint, backend.IdsFormatOf( system.MainPass ), $"{when}: the ids have an instance record only with -ids-normals" );
					Assert.AreEqual( idsNormals, layer.LastResolved is not null, $"{when}: normals only with -ids-normals" );
				}

				view.ObjectMotion = false;
				Frames( 8 );
				NoMotionWork( "never read" );
				Assert.AreEqual( 0, backend.ObjectMotionResolved, "no motion resolved without a reader" );

				view.ObjectMotion = true;
				Frames( 4 );
				var state = $"(motion ids {backend.ObjectMotionIds}, whole {backend.ExistingVisibility( system.MainPass )?.Whole}, format {backend.IdsFormatOf( system.MainPass )}, resolved {backend.ObjectMotionResolved}, skipped {backend.IdsNormalsSkipped}, frame {backend.GpuDrivenFrame})";
				Assert.IsTrue( backend.ObjectMotionIds, "the views keep ids for object motion while a frame reads it" );
				Assert.IsNotNull( layer.LastMotion, $"a frame that reads motion resolves it {state}" );
				Assert.IsNotNull( system.ObjectMotion, "and hands it to the engine's stages" );
				var resolved = backend.ObjectMotionResolved;
				Assert.IsTrue( resolved > 0, "object motion was resolved" );

				// The two-word target is kept for the hold after the last reader, written as one word's worth from the first frame
				view.ObjectMotion = false;
				Frames( (int)BackendDevice.IdsHoldFrames + 2 );
				NoMotionWork( "after reading stopped" );
				var settled = backend.ObjectMotionResolved;
				Frames( 4 );
				Assert.AreEqual( settled, backend.ObjectMotionResolved, "no motion resolved once nothing reads it" );
				Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			}
			finally
			{
				Device.WaitIdle();
				RenderHost.Current = previousHost;
			}
		}
	}

	/// <summary>
	/// A view's ids are as wide and as long-lived as what that view reads: while one view's frame reads object motion, its ids
	/// are two words, kept whole and resolved, and another view's, which reads nothing of them, stay one word and each call's
	/// own, drawing what it drew before the first view started reading motion.
	/// </summary>
	[TestMethod]
	public void ViewsKeepTheIdsTheyRead()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var moving = new RenderSystem { ParallelRecording = false };
			using var still = new RenderSystem { ParallelRecording = false };
			using var movingTarget = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Motion view" );
			using var stillTarget = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Still view" );
			var (world, view, _, _) = BoxScene( backend );
			var other = new RenderView { Name = "Still view", FieldOfView = view.FieldOfView, ZNear = view.ZNear, ZFar = view.ZFar, ClearColor = view.ClearColor, Viewport = view.Viewport, Position = view.Position, Rotation = view.Rotation };

			byte[] Frame( bool motion )
			{
				view.ObjectMotion = motion;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				moving.Render( world, view, movingTarget );
				still.Render( world, other, stillTarget );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( stillTarget.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( stillTarget.Color, ImageLayout.CopySource );
				return pixels;
			}

			Format IdsFormat( RenderSystem system ) => backend.ExistingVisibility( system.MainPass ) is { Ids.IsValid: true } visibility ? backend.Gpu.InfoOf( visibility.Ids ).Format : Format.Unknown;

			byte[] before = null;
			for ( int i = 0; i < 6; i++ ) before = Frame( false );
			Assert.AreEqual( Format.R32Uint, IdsFormat( moving ), "one-word ids while nothing reads motion" );
			Assert.AreEqual( Format.R32Uint, IdsFormat( still ) );

			byte[] after = null;
			var resolved = backend.ObjectMotionResolved;
			for ( int i = 0; i < 6; i++ ) after = Frame( true );
			Assert.IsTrue( backend.ObjectMotionResolved > resolved, "the view that reads motion resolves it" );
			Assert.AreEqual( Format.RG32Uint, IdsFormat( moving ), "two-word ids in the view that reads motion" );
			Assert.AreEqual( Format.R32Uint, IdsFormat( still ), "one-word ids in the view that doesn't" );
			Assert.IsFalse( backend.ExistingVisibility( still.MainPass ).Whole, "each of its calls' own" );
			CollectionAssert.AreEqual( before, after, "and it draws as it did" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>A box to slide on the left of the view and one that stays on the right, as <see cref="MovedBoxesGetTheirOwnMotion"/> draws.</summary>
	static (RenderWorld World, RenderView View, MeshObject Slider) SliderScene( BackendDevice backend )
	{
		var model = backend.LoadModel( "models/dev/box.vmdl" );
		if ( model is null ) Missing.Content( "models/dev/box.vmdl isn't built" );
		var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( "Object motion box", new Color( 0.6f, 0.6f, 0.6f ) ) };
		var mesh = new RenderMesh( model.Geometry, model.Bounds, [[draw]] );
		var scale = 90 / MathF.Max( MathF.Max( model.Bounds.Size.x, model.Bounds.Size.y ), model.Bounds.Size.z );
		var world = new RenderWorld();
		world.Lighting.SunShadowCascades = 0;
		MeshObject slider;
		world.Add( slider = new MeshObject( mesh, new Transform( new Vector3( 0, 120, 0 ), Rotation.From( 10, 25, 0 ), scale ) ) );
		world.Add( new MeshObject( mesh, new Transform( new Vector3( 0, -120, 0 ), Rotation.From( 20, 40, 10 ), scale ) ) );
		var view = new RenderView { Name = "Object motion test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
		view.Position = new Vector3( -480, 0, 120 );
		view.Rotation = Rotation.LookAt( new Vector3( 480, 0, -120 ).Normal );
		return (world, view, slider);
	}

	/// <summary>
	/// A warmed view that starts reading object motion gets it on that very frame: its prepass made its ids for that frame's
	/// reads, two words kept whole with the owner depth (made in place, no ids made ahead), so the slid box has this frame's
	/// slide, not camera motion and not a motion target left from before. With <c>-ids-normals</c> on too, whose resolve ran
	/// already; there the frames before had motion of an older slide that stopped, and none of it shows.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MotionOnTheFrameThatReadsIt( bool normals )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true, IdsNormals = normals };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

		// Process-wide: set only once nothing can leave the test before the finally that puts it back
		var ahead = BackendDevice.MakeVisibilityAhead;
		BackendDevice.MakeVisibilityAhead = false;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "First motion frame test" );
			var (world, view, slider) = SliderScene( backend );
			var layer = system.Layers.OfType<IdsNormalsLayer>().First();
			byte[] Frame( bool motion, Vector3 slide )
			{
				view.ObjectMotion = motion;
				slider.Transform = slider.Transform.WithPosition( slider.Transform.Position + slide );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				if ( layer.LastMotion is not { } texture ) return null;
				var (handle, layout) = BackendDevice.Unwrap( texture );
				var pixels = ReadBack( handle, layout );
				BackendDevice.SetLayout( texture, ImageLayout.CopySource );
				return pixels;
			}

			// With normals, an older slide's motion first, then frames that read none of it
			var old = new Vector3( 0, 9, 0 );
			if ( normals ) for ( int i = 0; i < 6; i++ ) Frame( true, old );
			for ( int i = 0; i < 40; i++ ) Frame( false, Vector3.Zero );
			Assert.AreEqual( normals ? Format.RG32Uint : Format.R32Uint, backend.IdsFormatOf( system.MainPass ), "one-word ids while nothing reads them, past the hold, but for the normals" );

			var slide = new Vector3( 0, 4, 0 );
			var resolved = backend.ObjectMotionResolved;
			var motion = Frame( true, slide );
			Assert.IsNotNull( motion, "the frame that reads motion has it" );
			Assert.AreEqual( resolved + 1, backend.ObjectMotionResolved, "resolved on that frame" );
			var texels = Texels( motion );
			var slid = texels.Where( t => t.Known && t.X < Width / 2 ).ToArray();
			Assert.IsTrue( slid.Length > 1000, $"the slid box's pixels know their motion on the first frame ({slid.Length})" );
			Assert.IsTrue( slid.All( t => (t.Motion + slide).Length < 0.05f ), "each by this frame's slide back" );
			Assert.AreEqual( 0, texels.Count( t => (t.Motion + old).Length < 0.05f ), "none of the older slide's motion" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			BackendDevice.MakeVisibilityAhead = ahead;
		}
	}

	/// <summary>
	/// With <c>-ids-normals</c>, a view whose frames don't resolve them (a reflection, as the 3D skybox) keeps
	/// one-word ids, each call's own, with no calls' table, while the camera's view resolves its normals.
	/// </summary>
	[TestMethod]
	public void NormalsLeaveViewsThatDontReadThem()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true, IdsNormals = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var camera = new RenderSystem { ParallelRecording = false };
			using var capture = new RenderSystem { ParallelRecording = false };
			using var cameraTarget = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Normals view" );
			using var captureTarget = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Capture view" );
			var (world, view, _, _) = BoxScene( backend );
			var other = new RenderView { Name = "Capture view", FieldOfView = view.FieldOfView, ZNear = view.ZNear, ZFar = view.ZFar, ClearColor = view.ClearColor, Viewport = view.Viewport, Position = view.Position, Rotation = view.Rotation, Reflection = true };
			var layer = camera.Layers.OfType<IdsNormalsLayer>().First();
			for ( int i = 0; i < 6; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				camera.Render( world, view, cameraTarget );
				capture.Render( world, other, captureTarget );
				Device.WaitIdle();
			}

			Assert.IsNotNull( layer.LastResolved, "the camera's view resolves its normals" );
			Assert.AreEqual( Format.RG32Uint, backend.IdsFormatOf( camera.MainPass ) );
			var captured = backend.ExistingVisibility( capture.MainPass );
			Assert.IsNotNull( captured, "the reflection view draws ids" );
			Assert.AreEqual( Format.R32Uint, backend.IdsFormatOf( capture.MainPass ), "one-word ids in the reflection view" );
			Assert.IsFalse( captured.Whole || captured.Resolves, "each of its calls' own, not resolved" );
			Assert.IsFalse( captured.IdsCalls.IsValid, "and no calls' table" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Recorded in parallel, calls that write no owner depth (as one that can't, a layered depth target) leave their pixels
	/// without object motion: the owner depth is cleared on the GPU before the calls, so the resolve, whichever worker records
	/// it, finds no owner there.
	/// </summary>
	[TestMethod]
	public void CallsWithoutOwnerDepthGiveNoMotion()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = true };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "No owner depth test" );
			var (world, view, slider) = SliderScene( backend );
			view.ObjectMotion = true;
			var layer = system.Layers.OfType<IdsNormalsLayer>().First();
			byte[] Frame()
			{
				slider.Transform = slider.Transform.WithPosition( slider.Transform.Position + new Vector3( 0, 4, 0 ) );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				if ( layer.LastMotion is not { } texture ) return null;
				var (handle, layout) = BackendDevice.Unwrap( texture );
				var pixels = ReadBack( handle, layout );
				BackendDevice.SetLayout( texture, ImageLayout.CopySource );
				return pixels;
			}

			for ( int i = 0; i < 6; i++ ) Frame();
			Assert.IsTrue( Texels( Frame() ).Count( t => t.Known ) > 1000, "with owner depth, the boxes' pixels have motion" );

			BackendContext.SkipOwnerDepth = true;
			var resolved = backend.ObjectMotionResolved;
			var texels = Texels( Frame() );
			Assert.IsTrue( backend.ObjectMotionResolved > resolved, "the resolve ran" );
			Assert.AreEqual( 0, texels.Count( t => t.Known || t.Motion != Vector3.Zero ), "without it, none" );
		}
		finally
		{
			BackendContext.SkipOwnerDepth = false;
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A camera that reads neither normals nor object motion from its ids never loads the resolve's module, even drawn
	/// GPU-driven with visibility: what its frame reads is asked before whether the device resolves ids at all.
	/// </summary>
	[TestMethod]
	public void ACameraThatReadsNothingLoadsNoResolve()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "No reader test" );
			var (world, view, _) = SliderScene( backend );
			for ( int i = 0; i < 4; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
			}

			Assert.IsTrue( backend.ExistingVisibility( system.MainPass ) is { IdsReady: true }, "the view draws ids" );
			Assert.IsFalse( backend.IdsNormalsShaderLooked, "nothing looked for the resolve's module" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A resolve whose dispatch doesn't run (a variant without compute bytecode) reports it, so the layer clears the normals and
	/// object motion it asked for: their targets, recycled from frames that had both, hold zeros, not those frames' values.
	/// </summary>
	[TestMethod]
	public void AResolveThatDoesntRunLeavesZeros()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true, IdsNormals = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Failed resolve test" );
			// An aggregate's boxes: their ids resolve to normals (its draws have corner runs) and to motion (zero, their objects known)
			var (world, view, _, _) = BoxScene( backend );
			view.ObjectMotion = true;
			var layer = system.Layers.OfType<IdsNormalsLayer>().First();
			(byte[] Normals, byte[] Motion) Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				byte[] Read( GpuTexture texture )
				{
					if ( texture is null ) return null;
					var (handle, layout) = BackendDevice.Unwrap( texture );
					var pixels = ReadBack( handle, layout );
					BackendDevice.SetLayout( texture, ImageLayout.CopySource );
					return pixels;
				}

				return (Read( layer.LastResolved ), Read( layer.LastMotion ));
			}

			(byte[] Normals, byte[] Motion) frame = default;
			for ( int i = 0; i < 300 && (i < 6 || backend.MeshletStore is { Pending: > 0 }); i++ )
			{
				frame = Frame();
				if ( backend.MeshletStore is { Pending: > 0 } ) Thread.Sleep( 10 );
			}

			frame = Frame();
			Assert.IsTrue( frame.Normals is not null && frame.Normals.Any( b => b != 0 ), "frames that resolve have normals" );
			Assert.IsTrue( frame.Motion is not null && Texels( frame.Motion ).Count( t => t.Known ) > 1000, "and object motion" );

			BackendContext.FailIdsResolve = true;
			frame = Frame();
			Assert.IsTrue( frame.Normals is not null && frame.Motion is not null, "the layer still hands its targets on" );
			Assert.IsTrue( frame.Normals.All( b => b == 0 ), "zero normals where the resolve didn't run" );
			Assert.IsTrue( frame.Motion.All( b => b == 0 ), "zero object motion where the resolve didn't run" );
		}
		finally
		{
			BackendContext.FailIdsResolve = false;
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary><c>Motion::Get</c>'s callers bind the object motion: <c>motion_vectors</c>, the upscalers' input, reads it.</summary>
	[TestMethod]
	public void MotionVectorsReadObjectMotion()
	{
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var shader = backend.Shaders.Load( "shaders/passes/frame/motion_vectors.shader" );
		if ( shader is null ) Missing.Content( "motion_vectors isn't built" );
		var variant = drawer.Variant( shader, new ShaderAttributes() );
		Assert.IsTrue( variant?.Resources.Any( r => r.Name == "BorealisObjectMotion" ) == true, "motion_vectors reads the object motion" );
	}

	/// <summary>
	/// <paramref name="test"/> on the scene <paramref name="scene"/> makes, drawn GPU-driven with the ids resolved: it gets a function
	/// that draws a frame and returns its object motion (RGBA16F texels), once the meshlets are published.
	/// </summary>
	void WithMotion( Func<BackendDevice, (RenderWorld World, RenderView View)> scene, Action<Func<byte[]>> test )
		=> WithMotion( scene, frame => test( () => frame().Motion ), 1 );

	void WithMotion( Func<BackendDevice, (RenderWorld World, RenderView View)> scene, Action<Func<(byte[] Motion, byte[] Colour)>> test, int samples )
		=> WithMotion( scene, frame => test( () => { var f = frame(); return (f.Motion, f.Colour); } ), samples, readSamples: false );

	/// <summary>
	/// The same at <paramref name="samples"/> samples, each frame's colour (resolved, RGBA16F texels) with its object motion.
	/// </summary>
	void WithMotion( Func<BackendDevice, (RenderWorld World, RenderView View)> scene, Action<Func<(byte[] Motion, byte[] Colour, SampleReadback.Sample[] Samples)>> test, int samples, bool readSamples )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		// Without -ids-normals: the view reading motion is what turns the ids' resolve on
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenMeshes = true, GpuDrivenSkinned = true, GpuDrivenVisibility = true, Meshlets = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsNormalsShader is null ) Assert.Inconclusive( "borealis_ids_normals_cs isn't built, or pass modules are off" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var (world, view) = scene( backend );
			view.ObjectMotion = true;
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Object motion test" );
			(byte[] Motion, byte[] Colour, SampleReadback.Sample[] Samples) Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				if ( system.Layers.OfType<IdsNormalsLayer>().First().LastMotion is not { } motion ) return default;
				var (texture, layout) = BackendDevice.Unwrap( motion );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( motion, ImageLayout.CopySource );
				var resolved = samples > 1 ? target.Resolved : target.Color;
				(texture, layout) = BackendDevice.Unwrap( resolved );
				var colour = ReadBack( texture, layout );
				BackendDevice.SetLayout( resolved, ImageLayout.CopySource );
				return (pixels, colour, readSamples ? SampleReadback.Read( backend, target, default, Width, Height, samples ) : null);
			}

			for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore is { Pending: > 0 }); i++ )
			{
				Frame();
				if ( backend.MeshletStore is { Pending: > 0 } ) Thread.Sleep( 10 );
			}

			test( () => Frame() is { Motion: not null } frame ? frame : throw new AssertFailedException( "the layer resolved the ids" ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>The object motion's texels: where each is, its world motion, and whether its object's last frame was known.</summary>
	static (int X, int Y, Vector3 Motion, bool Known)[] Texels( byte[] motion ) => Enumerable.Range( 0, Width * Height ).Select( i =>
	{
		float Half( int c ) => (float)BitConverter.ToHalf( motion, i * 8 + c * 2 );
		return (i % Width, i / Width, new Vector3( Half( 0 ), Half( 1 ), Half( 2 ) ), Half( 3 ) > 0);
	} ).ToArray();

	/// <summary>
	/// The ids' readers declare their image with an unknown format: the ids target is <c>R32_UINT</c> without normals from the
	/// ids and <c>R32G32_UINT</c> with them, and an image typed with a format (Slang types a <c>uint2</c> texture
	/// <c>Rg32ui</c>) reads undefined values through a view of another.
	/// </summary>
	[TestMethod]
	public void IdsReadersTakeEitherTarget()
	{
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var images = 0;
		foreach ( var path in (string[])["shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", "shaders/passes/gpu_driven/borealis_ids_normals_cs.shader"] )
		{
			var shader = backend.Shaders.Load( path );
			if ( shader is null ) Missing.Content( $"{path} isn't built" );
			foreach ( var msaa in (int[])[0, 1] )
			{
				var attributes = new ShaderAttributes();
				attributes.SetCombo( "D_MSAA", msaa );
				attributes.SetCombo( "D_IDS_NORMALS", 1 );
				attributes.SetCombo( "D_OBJECT_MOTION", 1 );
				var variant = drawer.Variant( shader, attributes );
				var spirv = variant?.Compute?.Bytecode?.Spirv ?? variant?.Compute?.Bytecode?.Shared?.Spirv;
				Assert.IsNotNull( spirv, $"{path} D_MSAA {msaa} compiled" );
				var ids = variant.Resources.Single( r => r.Name == "BorealisIds" );
				Assert.AreEqual( 0u, ImageFormatAt( spirv, ids.Set, ids.Binding ), $"{path} D_MSAA {msaa}: g_tIds's image format (0 is Unknown)" );
				images++;
			}
		}

		Assert.AreEqual( 4, images );
	}

	/// <summary>The format operand of the image type of the SPIR-V's variable at a set and binding.</summary>
	static uint ImageFormatAt( byte[] bytes, int set, int binding )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( bytes ).ToArray();
		var sets = new Dictionary<uint, uint>();
		var bindings = new Dictionary<uint, uint>();
		var types = new Dictionary<uint, uint[]>();
		var variables = new Dictionary<uint, uint>();
		for ( int at = 5; at < words.Length; )
		{
			var (op, count) = (words[at] & 0xffff, (int)(words[at] >> 16));
			var instruction = words.AsSpan( at, count );
			if ( op == 71 && instruction[2] == 34 ) sets[instruction[1]] = instruction[3];       // OpDecorate DescriptorSet
			if ( op == 71 && instruction[2] == 33 ) bindings[instruction[1]] = instruction[3];   // OpDecorate Binding
			if ( op is 25 or 27 or 28 or 29 or 32 ) types[instruction[1]] = instruction.ToArray();   // image, sampled image, arrays, pointer
			if ( op == 59 ) variables[instruction[2]] = instruction[1];                         // OpVariable: its pointer type
			at += count;
		}

		var variable = variables.Keys.Single( v => sets.TryGetValue( v, out var s ) && s == set && bindings.TryGetValue( v, out var b ) && b == binding );
		var type = types[variables[variable]];
		while ( (type[0] & 0xffff) != 25 ) type = types[(type[0] & 0xffff) == 32 ? type[3] : type[2]];
		return type[8];
	}

	/// <summary>
	/// One box model drawn five times in one aggregate, each turned and tipped its own way, and a view of them: what each
	/// instance's transform is, and the model's bounds. Inconclusive without the model.
	/// </summary>
	internal static (RenderWorld World, RenderView View, Transform[] Placed, BBox Box) BoxScene( BackendDevice backend )
	{
		var model = backend.LoadModel( "models/dev/box.vmdl" );
		if ( model is null ) Missing.Content( "models/dev/box.vmdl isn't built" );
		var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( "Ids normals box", new Color( 0.6f, 0.6f, 0.6f ) ) };
		var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
		var box = model.Bounds;
		var scale = 80 / MathF.Max( MathF.Max( box.Size.x, box.Size.y ), box.Size.z );
		var placed = Enumerable.Range( 0, 5 ).Select( i => new Transform( new Vector3( 0, i * 130 - 260, 0 ), Rotation.From( 15 + i * 9, 20 + i * 17, 5 * i ), scale ) ).ToArray();
		var fragments = placed.Select( ( transform, i ) =>
		{
			var bounds = box.Transform( transform );
			return new AggregateObject.FragmentDraw
			{
				Transform = Matrix3x4.From( transform ),
				BoundsMin = bounds.Mins,
				BoundsMax = bounds.Maxs,
				DrawTint = Vector3.One,
				Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
			};
		} ).ToArray();

		var world = new RenderWorld();
		world.Lighting.SunShadowCascades = 0;
		world.Lighting.AmbientColor = new Color( 0.3f, 0.3f, 0.3f, 1 );
		world.Add( new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true } );

		var view = new RenderView { Name = "Ids normals test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
		view.Position = new Vector3( -600, 30, 160 );
		view.Rotation = Rotation.LookAt( new Vector3( 600, -30, -160 ).Normal );
		return (world, view, placed, box);
	}

	/// <summary>
	/// The frame is the same with normals from the ids as without: the wider ids, cleared once a view instead of by each call,
	/// and each call's mark marking only its own ids, draw what the visibility-driven forward pass drew before.
	/// </summary>
	[TestMethod]
	public void TheFrameIsTheSameWithIdsNormals()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		byte[] Draw( bool idsNormals )
		{
			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true, IdsNormals = idsNormals };
			GpuDrivenTests.RequireGpuDrivenDepth( backend );
			var previousHost = RenderHost.Current;
			RenderHost.Current = new BackendRenderHost( backend );
			try
			{
				using var system = new RenderSystem { ParallelRecording = false };
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Ids normals frame test" );
				var (world, view, _, _) = BoxScene( backend );
				for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore is { Pending: > 0 }); i++ )
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
					if ( backend.MeshletStore is { Pending: > 0 } ) Thread.Sleep( 10 );
				}

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}
			finally
			{
				Device.WaitIdle();
				RenderHost.Current = previousHost;
			}
		}

		var without = Draw( false );
		var with = Draw( true );
		Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		var differ = 0;
		for ( int i = 0; i < without.Length; i++ )
		{
			if ( without[i] != with[i] ) differ++;
		}

		Assert.AreEqual( 0, differ, "bytes differ" );
	}

	/// <summary>The nearest of the placed boxes a ray meets: its instance, its face (axis * 2 + side) and its world normal, or instance -1.</summary>
	static (int Instance, int Face, Vector3 Normal) Cast( Transform[] placed, BBox box, Vector3 origin, Vector3 direction )
	{
		var best = (Instance: -1, Face: -1, Normal: Vector3.Zero);
		var nearest = float.MaxValue;
		for ( int i = 0; i < placed.Length; i++ )
		{
			var o = placed[i].Rotation.Inverse * (origin - placed[i].Position) / placed[i].Scale.x;
			var d = placed[i].Rotation.Inverse * direction / placed[i].Scale.x;
			var (enter, leave, face) = (float.MinValue, float.MaxValue, -1);
			for ( int axis = 0; axis < 3; axis++ )
			{
				var (oa, da) = (o[axis], d[axis]);
				if ( MathF.Abs( da ) < 1e-12f )
				{
					if ( oa < box.Mins[axis] || oa > box.Maxs[axis] ) enter = float.MaxValue;
					continue;
				}

				var (t0, t1) = ((box.Mins[axis] - oa) / da, (box.Maxs[axis] - oa) / da);
				var side = t0 < t1 ? 0 : 1;
				if ( MathF.Min( t0, t1 ) > enter ) (enter, face) = (MathF.Min( t0, t1 ), axis * 2 + side);
				leave = MathF.Min( leave, MathF.Max( t0, t1 ) );
			}

			if ( enter > leave || enter < 0 || enter >= nearest ) continue;
			nearest = enter;
			var local = Vector3.Zero;
			local[face / 2] = face % 2 == 0 ? -1 : 1;
			best = (i, face, placed[i].Rotation * local);
		}

		return best;
	}
}
