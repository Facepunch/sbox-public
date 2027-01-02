using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Source2.Models;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Skinned models on Borealis.Vulkan: posed by their bones, through the vertex shader for one weight and through compute
/// skinning and the vertex cache for more, as Borealis poses them on Source 2's device.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SkinningTests : RenderGpuTest
{
	const string Citizen = "models/citizen/citizen.vmdl";
	const string Human = "models/citizen_human/human.vmdl";
	const int Width = 192, Height = 192;

	/// <summary>
	/// The citizen read by Borealis.Source2 has its skinning: every mesh with bones has them mapped to model bones, and its
	/// many-weight meshes skin through the vertex cache.
	/// </summary>
	[TestMethod]
	public void ModelHasSkinning()
	{
		using var backend = new BackendDevice( Device );
		var mesh = backend.LoadModel( Citizen );
		if ( mesh is null ) Missing.Content( $"{Citizen} isn't built" );

		Assert.IsTrue( mesh.IsSkinned );
		Assert.IsTrue( mesh.BindPose.Length > 0 );
		var vertexCache = 0;
		for ( int m = 0; m < mesh.ModelMeshCount; m++ )
		{
			if ( mesh.SkinFor( m ) is not { } skin ) continue;
			Assert.AreEqual( skin.InverseBindPoses.Length, skin.MasterBones.Length );
			Assert.IsTrue( skin.MasterBones.All( b => b >= 0 && b < mesh.BindPose.Length ), $"mesh {m}'s bones are model bones" );
			Assert.IsTrue( skin.VertexCount > 0 );
			if ( skin.UsesVertexCache ) vertexCache++;
		}

		Assert.IsTrue( vertexCache > 0, "some meshes skin through the vertex cache" );
	}

	/// <summary>
	/// Bones move the model: the citizen with every bone raised and turned is drawn where the same citizen in its bind
	/// pose is drawn when the object itself is moved that way, and not where it stands unmoved.
	/// </summary>
	[TestMethod]
	public void BonesPoseTheModel()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( Citizen );
			if ( mesh is null ) Missing.Content( $"{Citizen} isn't built" );

			var moved = new Transform( new Vector3( 0, 12, 6 ), Rotation.FromYaw( 35 ) );
			var bindPose = mesh.BindPose.Select( ToTransform ).ToArray();
			var posed = bindPose.Select( x => moved.ToWorld( x ) ).ToArray();

			var still = Render( mesh, Transform.Zero, null );
			var objectMoved = Render( mesh, moved, null );
			var bonesMoved = Render( mesh, Transform.Zero, posed );

			var toObject = MeanDifference( bonesMoved, objectMoved );
			var toStill = MeanDifference( bonesMoved, still );
			Assert.IsTrue( MeanDifference( objectMoved, still ) > 2, "moving the object changes the picture" );
			Assert.IsTrue( toObject < 0.25, $"posed by bones as the moved object: mean difference {toObject:F3}" );
			Assert.IsTrue( toStill > 2, $"posed by bones, not standing still: mean difference {toStill:F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>The final bone moves by 30 units. Its 85/255 share should move the whole mesh by 10.</summary>
	[TestMethod]
	[DataRow( 5, 1 )]
	[DataRow( 8, 1 )]
	[DataRow( 8, 2 )]
	public void PackedWeightsMoveTheModel( int count, int indexSize )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			if ( backend.Content.TryRead( Citizen ) is not { } data ) { Missing.Content( $"{Citizen} isn't built" ); return; }
			var file = ModelFile.Read( data, backend.Content.TryRead );
			var source = file.Meshes[0];
			var packed = new ModelMesh
			{
				Name = source.Name,
				MeshGroupMask = source.MeshGroupMask,
				LodMask = 0xFF,
				Mins = source.Mins,
				Maxs = source.Maxs,
				Bones = source.Bones,
				BoneWeightCount = count,
				IndexBuffers = source.IndexBuffers,
				VertexBuffers = source.VertexBuffers.Select( Pack ).ToArray(),
				DrawCalls = source.DrawCalls
			};
			var mesh = BackendModel.Create( backend, file.WithMeshes( [packed] ) );
			var pose = mesh.BindPose.Select( ToTransform ).ToArray();
			var still = Render( mesh, Transform.Zero, pose );
			var raised = pose.Select( t => t.WithPosition( t.Position + Vector3.Up * 10 ) ).ToArray();
			var expected = Render( mesh, Transform.Zero, raised );
			pose[file.MeshBoneToModelBone( 0 )[count - 1]].Position += Vector3.Up * 30;
			var moved = Render( mesh, Transform.Zero, pose );
			Assert.IsTrue( MeanDifference( still, expected ) > 1, "the mesh moved visibly" );
			Assert.IsTrue( MeanDifference( moved, expected ) < 0.25, "the last influence contributed a third of the translation" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}

		MeshVertexBuffer Pack( MeshVertexBuffer vb )
		{
			var stride = vb.Stride + 8 * indexSize + 8;
			var bytes = new byte[vb.Count * stride];
			var fields = vb.Fields.Where( f => !f.Semantic.StartsWith( "BLEND", StringComparison.OrdinalIgnoreCase ) ).ToList();
			fields.Add( new( "BLENDINDICES", 0, indexSize == 1 ? ColorFormat.R16G16B16A16_UINT : ColorFormat.R32G32B32A32_UINT, vb.Stride, 0, false, 0 ) );
			fields.Add( new( "BLENDWEIGHT", 0, ColorFormat.R16G16B16A16_UNORM, stride - 8, 0, false, 0 ) );
			for ( int i = 0; i < vb.Count; ++i )
			{
				var row = bytes.AsSpan( i * stride, stride );
				vb.Data.AsSpan( i * vb.Stride, vb.Stride ).CopyTo( row );
				row[vb.Stride + (count - 1) * indexSize] = (byte)(count - 1);
				row[^8] = 170;
				row[stride - 8 + count - 1] = 85;
				row[(stride - 8 + count)..].Fill( 255 ); // Padding must never contribute.
			}
			return new MeshVertexBuffer( vb.Count, stride, [.. fields], bytes );
		}
	}

	/// <summary>
	/// Every mesh follows its bones, the one-weight ones skinned in the vertex shader too: the human's face close up, with
	/// every bone moved, is drawn as the human moved as an object is, eyes and jaw included, and not where it stood.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void EveryMeshFollowsItsBones( bool parallel, bool another )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( Human );
			if ( mesh is null ) Missing.Content( $"{Human} isn't built" );
			Assert.IsTrue( Enumerable.Range( 0, mesh.ModelMeshCount ).Any( m => mesh.SkinFor( m ) is { UsesVertexCache: false } ), "the human has one-weight meshes" );

			var moved = new Transform( new Vector3( 0, 9, 4 ), Rotation.FromYaw( 25 ) );
			var posed = mesh.BindPose.Select( x => moved.ToWorld( ToTransform( x ) ) ).ToArray();
			var head = moved.PointToWorld( new Vector3( 0, 0, mesh.Bounds.Mins.z + mesh.Bounds.Size.z * 0.93f ) );

			// Another of the same model behind it instances its skinned draws with this one
			MeshObject Behind() => another ? new MeshObject( mesh, new Transform( new Vector3( 60, 40, 0 ) ) ) : null;
			var objectMoved = Render( mesh, moved, null, null, head, 0.25f, extra: Behind(), parallel: parallel );
			var bonesMoved = Render( mesh, Transform.Zero, posed, null, head, 0.25f, extra: Behind(), parallel: parallel );
			Save( bonesMoved, Width, Height, $"skinning-bones-moved-face-{parallel}-{another}" );

			var differing = DifferingPixels( bonesMoved, objectMoved, 48 );
			Assert.IsTrue( differing < 20, $"the face posed by its bones is drawn as the moved object: {differing} pixels differ" );

			// The eyes alone pushed out of their sockets, the rest in its bind pose: the one-weight eye meshes go with them
			var skeleton = ((BackendModel)mesh.Geometry).File.Skeleton;
			var bind = mesh.BindPose.Select( ToTransform ).ToArray();
			var eyesOut = bind.ToArray();
			foreach ( var eye in new[] { "eye_L", "eye_R" } )
			{
				var bone = skeleton.IndexOf( eye );
				Assert.IsTrue( bone >= 0, $"the human has {eye}" );
				eyesOut[bone] = eyesOut[bone].WithPosition( eyesOut[bone].Position + new Vector3( 6, 0, 3 ) );
			}

			var face = new Vector3( 0, 0, mesh.Bounds.Mins.z + mesh.Bounds.Size.z * 0.93f );
			var still = Render( mesh, Transform.Zero, bind, null, face, 0.25f, extra: Behind(), parallel: parallel );
			var eyesMoved = Render( mesh, Transform.Zero, eyesOut, null, face, 0.25f, extra: Behind(), parallel: parallel );
			Save( eyesMoved, Width, Height, $"skinning-eyes-moved-{parallel}-{another}" );
			var eyesDiffer = DifferingPixels( eyesMoved, still, 48 );
			Assert.IsTrue( eyesDiffer > 30, $"the eyes follow their bones: {eyesDiffer} pixels differ" );

			// Frame by frame in one world: posed in the bind pose for two frames, then with the eyes out, the third frame draws
			// them out as a first frame with them out does, not where the frames before had them
			var later = RenderFrames( mesh, [bind, bind, eyesOut], face, 0.25f, Behind(), parallel );
			Save( later, Width, Height, $"skinning-eyes-moved-later-{parallel}-{another}" );
			var stale = DifferingPixels( later, eyesMoved, 48 );
			Assert.IsTrue( stale < 20, $"a later frame draws the pose it has: {stale} pixels differ from the eyes out drawn at once" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>Pixels of two RGBA8 pictures whose channels differ by more than <paramref name="threshold"/>.</summary>
	static int DifferingPixels( byte[] a, byte[] b, int threshold )
	{
		var count = 0;
		for ( int i = 0; i + 3 < a.Length; i += 4 )
		{
			if ( Math.Abs( a[i] - b[i] ) > threshold || Math.Abs( a[i + 1] - b[i + 1] ) > threshold || Math.Abs( a[i + 2] - b[i + 2] ) > threshold ) count++;
		}

		return count;
	}

	/// <summary>
	/// A mesh whose morphs don't fit the atlas gets no rectangle at all, beside meshes that do, which keep theirs: the
	/// one-texel stand-in it had read another mesh's texels for every vertex of a row. An unknown handle has none either.
	/// </summary>
	[TestMethod]
	public void MorphsThatDontFitTheAtlasGetNoRectangle()
	{
		using var backend = new BackendDevice( Device );
		var atlas = backend.Morphs;
		var small = new Borealis.Source2.Models.MorphSet { Width = 64, Height = 16 };
		var wide = new Borealis.Source2.Models.MorphSet { Width = MorphAtlas.LogicalWidth, Height = 16 };
		var first = atlas.Queue( small, null, [], [] );
		var overflow = atlas.Queue( wide, null, [], [] );
		var last = atlas.Queue( small, null, [], [] );
		atlas.Fit();

		var a = atlas.Subrect( first );
		var b = atlas.Subrect( last );
		Assert.AreEqual( default, atlas.Subrect( overflow ), "no room: no rectangle" );
		Assert.AreEqual( new Vector4( a.x, 64, a.z, 16 ), a, "the first keeps its place" );
		Assert.AreEqual( new Vector4( b.x, 64, b.z, 16 ), b, "and so does the one after" );
		Assert.IsTrue( a.x >= 1 && a.z >= 1 && (b.x >= a.x + 64 || b.z >= a.z + 16), $"apart: {a} {b}" );
		Assert.AreEqual( default, atlas.Subrect( 99 ), "an unknown handle has none" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Morphs move the face: the human's head with every flex controller at its maximum, composited into the morph atlas
	/// and skinned with <c>D_MORPH</c>, differs from it with none set, and with every controller at 0 it doesn't. The atlas
	/// is as tall as the face needs rather than native's 1024 (16 MB), is freed once nothing has morphed for a while, and
	/// made again the face morphs the same.
	/// </summary>
	[TestMethod]
	public void MorphsMoveTheFace()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( Human );
			if ( mesh is null ) Missing.Content( $"{Human} isn't built" );
			var model = ((BackendModel)mesh.Geometry).File;
			var controllers = model.Meshes.Where( x => x.Morphs is not null ).SelectMany( x => x.Morphs.Controllers ).DistinctBy( x => x.Name ).ToArray();
			Assert.IsTrue( controllers.Length > 0, "the human has flex controllers" );

			// The face, close up
			var head = new Vector3( 0, 0, mesh.Bounds.Mins.z + mesh.Bounds.Size.z * 0.93f );
			var none = Render( mesh, Transform.Zero, null, null, head, 0.25f );

			var zero = new BackendMorphs( backend );
			foreach ( var c in controllers ) zero.Set( c.Name, 0 );
			var unweighted = Render( mesh, Transform.Zero, null, zero, head, 0.25f );

			var full = new BackendMorphs( backend );
			foreach ( var c in controllers ) full.Set( c.Name, c.Max );
			var morphed = Render( mesh, Transform.Zero, null, full, head, 0.25f );
			Save( morphed, Width, Height, "skinning-morphed-face" );

			var toNone = MeanDifference( morphed, none );
			Assert.IsTrue( toNone > 1, $"morphs change the face: mean difference {toNone:F3}" );
			Assert.IsTrue( MeanDifference( unweighted, none ) < 0.05, "nothing weighted, nothing moves" );

			var height = backend.Morphs.MadeHeight;
			Assert.IsTrue( height >= MorphAtlas.MinHeight && height < MorphAtlas.MaxHeight, $"the atlas is as tall as the face needs: {height} texels" );
			for ( int i = 0; i <= MorphAtlas.IdleFrames; i++ ) backend.BeginFrame();
			Assert.AreEqual( 0, backend.Morphs.MadeHeight, "freed with nothing morphing" );
			var again = Render( mesh, Transform.Zero, null, full, head, 0.25f );
			Assert.AreEqual( height, backend.Morphs.MadeHeight, "made again as tall" );
			var toFirst = MeanDifference( again, morphed );
			Assert.IsTrue( toFirst < 0.05, $"the face morphs the same in the atlas made again: mean difference {toFirst:F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Skinned draws go GPU-driven (<see cref="BackendDevice.GpuDrivenSkinned"/>): the posed citizen, its many-weight meshes from
	/// the vertex cache and its one-weight ones skinned in the vertex shader, depth, shadows and forward, draws in more
	/// GPU-driven batches than with the switch off, and looks the same.
	/// </summary>
	[TestMethod]
	public void SkinnedDrawsGpuDriven()
	{
		var previousHost = RenderHost.Current;
		try
		{
			(byte[] Pixels, long Batches) Draw( bool skinned )
			{
				using var backend = new BackendDevice( Device ) { GpuDrivenSkinned = skinned, TimeDraws = true };
				RenderHost.Current = new BackendRenderHost( backend );
				var mesh = backend.LoadModel( Citizen );
				if ( mesh is null ) Missing.Content( $"{Citizen} isn't built" );

				var moved = new Transform( new Vector3( 0, 12, 6 ), Rotation.FromYaw( 35 ) );
				var posed = mesh.BindPose.Select( ToTransform ).Select( x => moved.ToWorld( x ) ).ToArray();
				Render( mesh, Transform.Zero, posed );
				var batches = backend.DrawTimes.GpuDrivenBatches;
				var pixels = Render( mesh, Transform.Zero, posed );
				return (pixels, backend.DrawTimes.GpuDrivenBatches - batches);
			}

			var cpuDriven = Draw( false );
			var gpuDriven = Draw( true );
			Save( gpuDriven.Pixels, Width, Height, "skinning-gpudriven" );

			Assert.IsTrue( gpuDriven.Batches > cpuDriven.Batches, $"skinned draws go GPU-driven: {gpuDriven.Batches} batches against {cpuDriven.Batches}" );
			var difference = MeanDifference( gpuDriven.Pixels, cpuDriven.Pixels );
			Assert.IsTrue( difference < 0.25, $"GPU-driven skinned draws look as the CPU-driven ones: mean difference {difference:F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// With the raw buffer array nearly full, a skinned model made after that still loads (Strike Force's models threw "out
	/// of raw buffer slots" every frame and its frame drew black): its vertex buffers get no slot, leaving the last ones to
	/// the GPU-driven pages and views, its draws draw CPU-driven, and it looks as with GPU-driven skinning off.
	/// </summary>
	[TestMethod]
	public void SkinnedModelsLoadWithTheRawBufferArrayNearlyFull()
	{
		var previousHost = RenderHost.Current;
		var fillers = new List<BufferHandle>();
		try
		{
			byte[] cpuDriven;
			using ( var backend = new BackendDevice( Device ) { GpuDrivenSkinned = false } )
			{
				RenderHost.Current = new BackendRenderHost( backend );
				var mesh = backend.LoadModel( Citizen );
				if ( mesh is null ) Missing.Content( $"{Citizen} isn't built" );
				cpuDriven = Render( mesh, Transform.Zero, mesh.BindPose.Select( ToTransform ).ToArray() );
			}

			using ( var backend = new BackendDevice( Device ) { GpuDrivenSkinned = true } )
			{
				RenderHost.Current = new BackendRenderHost( backend );

				// Loaded once first, so the GPU-driven pages the second copy's indices go in are there
				var first = backend.LoadModel( Citizen );
				if ( first is null ) Missing.Content( $"{Citizen} isn't built" );
				Assert.AreEqual( 0, backend.SkinnedBuffersWithoutSlot );

				while ( true )
				{
					var filler = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "raw buffer slot filler" } );
					fillers.Add( filler );
					if ( !Device.TryBindlessIndex( filler, out _, BackendDevice.RawBufferReserve ) ) break;
				}

				var mesh = backend.LoadModel( Citizen );
				Assert.IsNotNull( mesh, "made with the raw buffer array nearly full" );
				Assert.IsTrue( backend.SkinnedBuffersWithoutSlot > 0, "its vertex buffers got no slot" );

				var pixels = Render( mesh, Transform.Zero, mesh.BindPose.Select( ToTransform ).ToArray() );
				Save( pixels, Width, Height, "skinning-no-raw-buffer-slot" );
				var difference = MeanDifference( pixels, cpuDriven );
				Assert.IsTrue( difference < 0.25, $"drawn CPU-driven, it looks as with GPU-driven skinning off: mean difference {difference:F3}" );

				// With every slot taken it's still made, rather than throwing
				while ( true )
				{
					var filler = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "raw buffer slot filler" } );
					fillers.Add( filler );
					if ( !Device.TryBindlessIndex( filler, out _ ) ) break;
				}

				Assert.IsNotNull( backend.LoadModel( Citizen ), "made with the raw buffer array full" );
			}
		}
		finally
		{
			Device.WaitIdle();
			foreach ( var filler in fillers ) Device.Destroy( filler );
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>A model-space bone (<c>matrix3x4_t</c> rows) as a transform.</summary>
	internal static Transform ToTransform( Matrix3x4 m )
	{
		var matrix = new System.Numerics.Matrix4x4(
			m.Row0.x, m.Row1.x, m.Row2.x, 0,
			m.Row0.y, m.Row1.y, m.Row2.y, 0,
			m.Row0.z, m.Row1.z, m.Row2.z, 0,
			m.Row0.w, m.Row1.w, m.Row2.w, 1 );
		System.Numerics.Matrix4x4.Decompose( matrix, out _, out var rotation, out var position );
		return new Transform( new Vector3( position.X, position.Y, position.Z ), new Rotation( rotation.X, rotation.Y, rotation.Z, rotation.W ) );
	}

	/// <summary>
	/// The model drawn from a fixed camera in one render system and world over several frames, posed by each frame's bones in
	/// turn, the last frame as 8-bit sRGB: what a frame draws has to follow the pose that frame has, not one before.
	/// </summary>
	byte[] RenderFrames( RenderMesh mesh, Transform[][] frames, Vector3 focus, float distance, RenderObject extra = null, bool parallel = false )
	{
		var system = new RenderSystem { ParallelRecording = parallel };
		var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skinning" );
		try
		{
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( -0.4f, 0.6f, -0.7f ).Normal;
			world.Lighting.AmbientColor = new Color( 0.2f, 0.2f, 0.2f, 1 );
			var obj = new MeshObject( mesh, Transform.Zero ) { LocalBounds = new BBox( mesh.Bounds.Mins - 40, mesh.Bounds.Maxs + 40 ) };
			world.Add( obj );
			if ( extra is not null ) world.Add( extra );

			var view = new RenderView { Name = "Skinning", FieldOfView = 60, ClearColor = new Color( 0.1f, 0.2f, 0.9f ), Viewport = new Rect( 0, 0, Width, Height ) };
			var size = mesh.Bounds.Size.Length;
			view.Rotation = Rotation.From( 20, 160, 0 );
			view.Position = focus - view.Rotation.Forward * size * distance;
			view.ZNear = size * 0.05f;
			view.ZFar = size * 10;

			foreach ( var bones in frames )
			{
				obj.SetBones( bones );
				Device.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
			}

			var (texture, layout) = BackendDevice.Unwrap( target.Color );
			return ToRgba8( ReadBack( texture, layout ) );
		}
		finally
		{
			Device.WaitIdle();
			target.Dispose();
			system.Dispose();
		}
	}

	/// <summary>The model drawn once from a fixed camera, as 8-bit sRGB.</summary>
	byte[] Render( RenderMesh mesh, Transform transform, Transform[] bones, IMorphSource morphs = null, Vector3? focus = null, float distance = 1.4f, GpuMaterial material = null, ShaderParameters objectAttributes = null, ShaderParameters viewAttributes = null, RenderObject extra = null, bool parallel = false, DeformationVolume[] volumes = null, Vector4[] anchors = null )
		=> RenderFrames( mesh, transform, [null], bones, morphs, focus, distance, material, objectAttributes, viewAttributes, extra, parallel, volumes, anchors )[0];

	/// <summary>
	/// The same object drawn a frame per step, each step changing it before its frame (null leaves it), as 8-bit sRGB.
	/// </summary>
	byte[][] RenderFrames( RenderMesh mesh, Transform transform, Action<MeshObject>[] steps, Transform[] bones = null, IMorphSource morphs = null, Vector3? focus = null, float distance = 1.4f, GpuMaterial material = null, ShaderParameters objectAttributes = null, ShaderParameters viewAttributes = null, RenderObject extra = null, bool parallel = false, DeformationVolume[] volumes = null, Vector4[] anchors = null )
	{
		var system = new RenderSystem { ParallelRecording = parallel };
		var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skinning" );
		try
		{
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( -0.4f, 0.6f, -0.7f ).Normal;
			world.Lighting.AmbientColor = new Color( 0.2f, 0.2f, 0.2f, 1 );
			var obj = new MeshObject( mesh, transform ) { MorphSource = morphs, MaterialOverride = material, Attributes = objectAttributes, DeformationVolumes = volumes ?? [], DeformationAnchors = anchors ?? [] };
			if ( bones is not null )
			{
				obj.SetBones( bones );
				obj.LocalBounds = new BBox( mesh.Bounds.Mins - 40, mesh.Bounds.Maxs + 40 );
			}
			else if ( volumes is not null )
			{
				obj.LocalBounds = new BBox( mesh.Bounds.Mins - mesh.Bounds.Size, mesh.Bounds.Maxs + mesh.Bounds.Size );
			}

			world.Add( obj );
			if ( extra is not null ) world.Add( extra );

			var view = new RenderView { Name = "Skinning", FieldOfView = 60, ClearColor = new Color( 0.1f, 0.2f, 0.9f ), Viewport = new Rect( 0, 0, Width, Height ), ViewAttributes = viewAttributes };
			var size = mesh.Bounds.Size.Length;
			view.Rotation = Rotation.From( 20, 160, 0 );
			view.Position = (focus ?? mesh.Bounds.Center) - view.Rotation.Forward * size * distance;
			view.ZNear = size * 0.05f;
			view.ZFar = size * 10;

			var frames = new byte[steps.Length][];
			for ( int i = 0; i < steps.Length; i++ )
			{
				steps[i]?.Invoke( obj );

				Device.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();

				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				frames[i] = ToRgba8( ReadBack( texture, layout ) );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
			}

			return frames;
		}
		finally
		{
			Device.WaitIdle();
			target.Dispose();
			system.Dispose();
		}
	}

	/// <summary>
	/// A model built in code morphs as a compiled one does, skinned or not. The model read the way a model built with
	/// ModelBuilder is read for drawing (its buffers given apart, with morph sets made from its meshes' deltas:
	/// <see cref="Borealis.Source2.Models.ModelFile.ReadWithMeshBuffers"/>, <see cref="Borealis.Source2.Models.MorphSet.FromDeltas"/>),
	/// with a morph that raises every vertex, draws at weight 0 as it does unmorphed, and at weight 1 as the model moved up
	/// that far does. The mannequin has bones; the box has none, so it skins with no weights, by its transform.
	/// </summary>
	[TestMethod]
	[DataRow( "models/citizen_mannequin/mannequin.vmdl", true )]
	[DataRow( "models/dev/box.vmdl", false )]
	public void RuntimeMorphsMoveTheModel( string path, bool skinned )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			if ( backend.Content.TryRead( path ) is not { } data ) { Missing.Content( $"{path} isn't built" ); return; }
			var compiled = Borealis.Source2.Models.ModelFile.Read( data, backend.Content.TryRead );
			Assert.AreEqual( skinned, compiled.IsSkinned, "skinned as the test expects" );
			Assert.IsFalse( compiled.HasMorphs, "no morphs of its own" );

			var raise = new System.Numerics.Vector3( 0, 0, compiled.Maxs.Z - compiled.Mins.Z ) * 0.1f;
			var file = Borealis.Source2.Models.ModelFile.ReadWithMeshBuffers( data, backend.Content.TryRead,
				i => ([.. compiled.Meshes[i].VertexBuffers], [.. compiled.Meshes[i].IndexBuffers]),
				i =>
				{
					var count = compiled.Meshes[i].VertexBuffers.Sum( x => x.Count );
					var deltas = Enumerable.Range( 0, count ).Select( v => new Borealis.Source2.Models.MorphVertexDelta( v, raise, default ) ).ToArray();
					return Borealis.Source2.Models.MorphSet.FromDeltas( count, [("raise", deltas)] );
				} );
			Assert.IsTrue( file.Meshes.All( x => x.Morphs?.RuntimeAtlas is not null ), "every mesh has its morph" );

			var mesh = BackendModel.Create( backend, file );
			Assert.IsTrue( mesh.IsSkinned, "it skins on the GPU, as it can morph" );
			var plain = Render( mesh, Transform.Zero, null );
			var moved = Render( mesh, new Transform( new Vector3( raise.X, raise.Y, raise.Z ) ), null );

			var zero = new BackendMorphs( backend );
			zero.Set( "raise", 0 );
			var unweighted = Render( mesh, Transform.Zero, null, zero );

			var full = new BackendMorphs( backend );
			full.Set( "raise", 1 );
			var morphed = Render( mesh, Transform.Zero, null, full );
			Save( morphed, Width, Height, $"skinning-runtime-morph-{(skinned ? "skinned" : "rigid")}" );

			var toPlain = MeanDifference( morphed, plain );
			var toMoved = MeanDifference( morphed, moved );
			Assert.IsTrue( MeanDifference( unweighted, plain ) < 0.05, $"at weight 0 nothing moves: mean difference {MeanDifference( unweighted, plain ):F3}" );
			Assert.IsTrue( toPlain > 1, $"at weight 1 it moves: mean difference {toPlain:F3}" );
			Assert.IsTrue( toMoved < 0.25, $"at weight 1 it's where the model moved up is: mean difference {toMoved:F3} (unmoved {toPlain:F3})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Deformation volumes move a model without bones or morphs (sbox-public#12523). The box, rigid and in the shared pages,
	/// under a volume that moves everything up draws as the box moved up that far does, skinned with no weights by its
	/// transform, drawn GPU-driven or not; without volumes it draws rigid, where it stands.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void DeformationMovesABonelessModel( bool gpuDriven )
	{
		const string path = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDriven = gpuDriven };
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( path );
			if ( mesh is null ) { Missing.Content( $"{path} isn't built" ); return; }
			Assert.IsFalse( mesh.IsSkinned, "the box has no bones or morphs" );
			Assert.IsTrue( mesh.Deformable, "but can be deformed" );

			var raise = new Vector3( 0, 0, mesh.Bounds.Size.z * 0.1f );
			Assert.IsFalse( new MeshObject( mesh, Transform.Zero ).IsSkinned, "undeformed, it draws rigid" );
			var plain = Render( mesh, Transform.Zero, null );
			var moved = Render( mesh, new Transform( raise ), null );

			var deformed = Render( mesh, Transform.Zero, null, volumes: [MoveBy( raise )] );
			Save( deformed, Width, Height, $"skinning-deformed-rigid{(gpuDriven ? "-gpudriven" : "")}" );

			var toPlain = MeanDifference( deformed, plain );
			var toMoved = MeanDifference( deformed, moved );
			Assert.IsTrue( toPlain > 1, $"deformed, it moves: mean difference {toPlain:F3}" );
			Assert.IsTrue( toMoved < 0.25, $"it's where the box moved up is: mean difference {toMoved:F3} (unmoved {toPlain:F3})" );

			var again = Render( mesh, Transform.Zero, null );
			Assert.IsTrue( MeanDifference( again, plain ) < 0.05, $"undeformed again, it draws where it stands: mean difference {MeanDifference( again, plain ):F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A model without bones deformed rigidly (<c>SkinnedModelRenderer.DeformationModeType.Rigid</c>) moves as one piece,
	/// by the one anchor at its origin: a volume that scales it about the origin leaves it where it stands, where deformed
	/// as usual it grows, and one that moves it moves it.
	/// </summary>
	[TestMethod]
	public void RigidDeformationMovesABonelessModelAsOnePiece()
	{
		const string path = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( path );
			if ( mesh is null ) { Missing.Content( $"{path} isn't built" ); return; }

			var raise = new Vector3( 0, 0, mesh.Bounds.Size.z * 0.1f );
			Vector4[] origin = [default];
			var plain = Render( mesh, Transform.Zero, null );
			var moved = Render( mesh, new Transform( raise ), null );

			var reshaped = Render( mesh, Transform.Zero, null, volumes: [Transforming( 1.5f, Vector3.Zero )] );
			var rigid = Render( mesh, Transform.Zero, null, volumes: [Transforming( 1.5f, Vector3.Zero )], anchors: origin );
			var rigidMoved = Render( mesh, Transform.Zero, null, volumes: [MoveBy( raise )], anchors: origin );
			Save( rigid, Width, Height, "skinning-deformed-rigid-anchored" );

			Assert.IsTrue( MeanDifference( reshaped, plain ) > 1, $"deformed as usual, it grows: mean difference {MeanDifference( reshaped, plain ):F3}" );
			Assert.IsTrue( MeanDifference( rigid, plain ) < 0.25, $"rigid, it isn't reshaped: mean difference {MeanDifference( rigid, plain ):F3}" );
			Assert.IsTrue( MeanDifference( rigidMoved, moved ) < 0.25, $"rigid, it still moves: mean difference {MeanDifference( rigidMoved, moved ):F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// One boneless object deformed, then not, then deformed again draws each frame as a fresh object would: volumes rebin
	/// it to the vertex cache and back to its rigid draws, GPU-driven or not.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void DeformingABonelessModelRebinsIt( bool gpuDriven )
	{
		const string path = "models/dev/box.vmdl";
		using var backend = new BackendDevice( Device ) { GpuDriven = gpuDriven };
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( path );
			if ( mesh is null ) { Missing.Content( $"{path} isn't built" ); return; }

			var raise = new Vector3( 0, 0, mesh.Bounds.Size.z * 0.1f );
			var plain = Render( mesh, Transform.Zero, null );
			var moved = Render( mesh, new Transform( raise ), null );

			var bounds = new BBox( mesh.Bounds.Mins - mesh.Bounds.Size, mesh.Bounds.Maxs + mesh.Bounds.Size );
			void Deform( MeshObject obj ) { obj.DeformationVolumes = [MoveBy( raise )]; obj.LocalBounds = bounds; }
			void Undeform( MeshObject obj ) => obj.DeformationVolumes = [];

			var frames = RenderFrames( mesh, Transform.Zero, [null, Deform, Undeform, Deform] );
			byte[][] expected = [plain, moved, plain, moved];
			for ( int i = 0; i < frames.Length; i++ )
			{
				var difference = MeanDifference( frames[i], expected[i] );
				Assert.IsTrue( difference < 0.25, $"frame {i} draws as a fresh object would: mean difference {difference:F3}" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>A volume over everything that moves it by <paramref name="offset"/> (<see cref="Transforming"/>).</summary>
	static DeformationVolume MoveBy( Vector3 offset ) => Transforming( 1, offset );

	/// <summary>
	/// A volume over everything that scales it about the origin by <paramref name="scale"/> and moves it by
	/// <paramref name="offset"/>: an infinite shape (<c>DEFORMATION_SHAPE_INFINITE</c>) at full weight, transforming
	/// (<c>DEFORMATION_OP_TRANSFORM</c>) with normals kept (<c>DEFORMATION_NORMAL_PRESERVE</c>).
	/// </summary>
	static DeformationVolume Transforming( float scale, Vector3 offset ) => new()
	{
		ModelToVolumeRow0 = new Vector4( 1, 0, 0, 0 ),
		ModelToVolumeRow1 = new Vector4( 0, 1, 0, 0 ),
		ModelToVolumeRow2 = new Vector4( 0, 0, 1, 0 ),
		VolumeToModelRow0 = new Vector4( 1, 0, 0, 0 ),
		VolumeToModelRow1 = new Vector4( 0, 1, 0, 0 ),
		VolumeToModelRow2 = new Vector4( 0, 0, 1, 0 ),
		AmountFalloff = new Vector4( 1, 0, 0, 0 ),
		WeightOperation = new Vector4( 1, 2, 2, 0 ),
		CenterShape = new Vector4( 0, 0, 0, 1000 ),
		TransformRow0 = new Vector4( scale, 0, 0, offset.x ),
		TransformRow1 = new Vector4( 0, scale, 0, offset.y ),
		TransformRow2 = new Vector4( 0, 0, scale, offset.z ),
	};

	/// <summary>
	/// A frame that needs more of the vertex cache than its region after its skinning was recorded (a nested view, here an
	/// object that draws before the citizen's colour pass) doesn't move the cache to another buffer under it: the draws
	/// recorded after still read what the skinning wrote, and the citizen draws as in a frame that needed no more.
	/// </summary>
	[TestMethod]
	public void VertexCacheRoomMidFrameKeepsWhatTheFrameSkinned()
	{
		using var backend = new BackendDevice( Device ) { GpuDriven = false };
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		try
		{
			var mesh = backend.LoadModel( Citizen );
			if ( mesh is null ) Missing.Content( $"{Citizen} isn't built" );
			var posed = mesh.BindPose.Select( ToTransform ).ToArray();

			var plain = Render( mesh, Transform.Zero, posed );
			Render( mesh, Transform.Zero, posed );
			var hog = new VertexCacheHog( backend ) { IsOpaque = true, LocalBounds = new BBox( new Vector3( -10000, -10000, -10000 ), new Vector3( 10000, 10000, 10000 ) ) };
			var asked = Render( mesh, Transform.Zero, posed, extra: hog );
			Assert.IsTrue( hog.Asked, "the object asked for more of the cache mid-frame" );
			Assert.IsTrue( MeanDifference( plain, asked ) < 0.5, $"the citizen drew as before ({MeanDifference( plain, asked ):F2} apart)" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A frame skinning far more than the cache holds never grows it under itself: past its room it gets none, with no vertex
	/// handed out twice, and the next frame grows to fit all it asked for.
	/// </summary>
	[TestMethod]
	public void VertexCacheGrowsOnlyAsAFrameStarts()
	{
		using var backend = new BackendDevice( Device ) { GpuDriven = false };
		var taken = new List<(int First, int Count)>();
		for ( int i = 0; i < 24; i++ ) taken.Add( (backend.AllocateVertexCache( 51505 ), 51505) );
		var growths = backend.VertexCacheGrowths;

		Assert.IsTrue( taken.Any( x => x.First < 0 ), "the frame ran out of room" );
		var sorted = taken.Where( x => x.First >= 0 ).OrderBy( x => x.First ).ToList();
		for ( int i = 1; i < sorted.Count; i++ ) Assert.IsTrue( sorted[i - 1].First + sorted[i - 1].Count <= sorted[i].First, $"allocations {i - 1} and {i} overlap" );
		Assert.AreEqual( 1, growths, "it grew only as the frame started" );

		Device.BeginFrame();
		for ( int i = 0; i < 24; i++ ) Assert.IsTrue( backend.AllocateVertexCache( 51505 ) >= 0, $"the next frame had room for allocation {i}" );
		Assert.AreEqual( growths + 1, backend.VertexCacheGrowths, "the next frame grew once, as it started" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Once frames have needed under a quarter of the vertex cache for a while, it's made smaller to fit them as a frame
	/// starts: grown for a map's skinned crowd, it kept that size at the menu after.
	/// </summary>
	[TestMethod]
	public void VertexCacheShrinksOnceFramesNeedLittle()
	{
		using var backend = new BackendDevice( Device ) { GpuDriven = false, VertexCacheShrinkFrames = 3, VertexCacheShrinkSeconds = 0 };
		int Capacity() => (int)typeof( BackendDevice ).GetField( "vertexCacheCapacity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance ).GetValue( backend );

		for ( int frame = 0; frame < 2; frame++ )
		{
			Device.BeginFrame();
			Assert.IsTrue( backend.AllocateVertexCache( 400000 ) >= 0 );
		}

		var grown = Capacity();
		Assert.IsTrue( grown >= 400000, "it grew to fit a frame" );
		for ( int frame = 0; frame < 3; frame++ )
		{
			Device.BeginFrame();
			Assert.IsTrue( backend.AllocateVertexCache( 1000 ) >= 0 );
			Assert.AreEqual( grown, Capacity(), "not yet" );
		}

		for ( int frame = 0; frame < 3 && backend.VertexCacheShrinks == 0; frame++ )
		{
			Device.BeginFrame();
			Assert.IsTrue( backend.AllocateVertexCache( 1000 ) >= 0 );
		}

		Assert.AreEqual( 1, backend.VertexCacheShrinks );
		Assert.AreEqual( 1 << 16, Capacity(), "made as small as it goes" );
		Assert.IsTrue( Device.IsAlive( backend.VertexCacheBuffer ) );
		Device.WaitIdle();
	}

	/// <summary>Asks for a whole region of the vertex cache the first time it draws.</summary>
	sealed class VertexCacheHog( BackendDevice backend ) : CustomObject
	{
		public bool Asked;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer )
		{
			if ( Asked ) return;
			Asked = true;
			var capacity = (int)typeof( BackendDevice ).GetField( "vertexCacheCapacity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance ).GetValue( backend );
			backend.AllocateVertexCache( capacity );
		}
	}

	static double MeanDifference( byte[] a, byte[] b )
	{
		long total = 0;
		for ( int i = 0; i < a.Length; i++ )
		{
			if ( (i & 3) != 3 ) total += Math.Abs( a[i] - b[i] );
		}

		return total / (a.Length * 0.75);
	}

	static byte[] ToRgba8( byte[] halfs )
	{
		var pixels = new byte[Width * Height * 4];
		for ( int i = 0; i < pixels.Length; i++ )
		{
			var linear = Math.Clamp( (float)BitConverter.ToHalf( halfs, i * 2 ), 0, 1 );
			pixels[i] = (byte)(MathF.Pow( linear, 1 / 2.2f ) * 255 + 0.5f);
		}

		return pixels;
	}
}
