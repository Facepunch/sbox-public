using Sandbox.Engine;

namespace SceneTests;

[TestClass]
public class ModelThumbnailLifetimeTests
{
	static GlobalContext CreateContext() => new()
	{
		TypeLibrary = GlobalContext.Current.TypeLibrary,
		NodeLibrary = GlobalContext.Current.NodeLibrary,
		FileMount = GlobalContext.Current.FileMount,
		JsonSerializerOptions = GlobalContext.Current.JsonSerializerOptions
	};

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ClosingContextReleasesItsPreviewScene( bool shutdown )
	{
		var context = CreateContext();
		using var scope = new GlobalContext.GlobalContextScope( context );
		try
		{
			Assert.IsNull( context.ModelThumbnails, "An unused context must not allocate a studio" );
			context.ModelThumbnails = new ModelThumbnailRenderer();
			var scene = context.ModelThumbnails.Scene;
			Assert.IsTrue( scene.IsValid );
			Assert.IsFalse( scene.HasPhysicsWorld, "Model thumbnails don't simulate physics" );

			if ( shutdown ) context.Shutdown();
			else context.Reset();

			Assert.IsFalse( scene.IsValid, "The preview scene must not survive its owning context" );
			Assert.IsNull( context.ModelThumbnails );
		}
		finally
		{
			context.Shutdown();
		}
	}

	[TestMethod]
	public async Task AsyncCapturesSurviveStudioReuseAndReleaseTheirModels()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var backend = (BorealisVulkanRenderBackend)RenderBackend.Default;
		var errorsBefore = backend.ValidationErrors;
		var model = Model.Load( "models/dev/box.vmdl" );
		Assert.IsNotNull( model );
		using var studio = new ModelThumbnailRenderer();
		using var first = new Bitmap( 128, 128 );
		using var second = new Bitmap( 64, 64 );
		using var cancellation = new System.Threading.CancellationTokenSource();
		try
		{
			var firstRead = studio.StartRenderAsync( model, first, new Vector2( 256, 256 ), false, cancellation.Token );
			var secondRead = studio.StartRenderAsync( model, second, new Vector2( 128, 128 ), false, cancellation.Token );
			cancellation.CancelAfter( System.TimeSpan.FromSeconds( 10 ) );
			Assert.AreEqual( 0, studio.Scene.GetAllComponents<ModelRenderer>().Count(), "Submitted captures must release their models before readback completes." );

			var reads = Task.WhenAll( firstRead, secondRead );
			for ( int i = 0; i < 200 && !reads.IsCompleted; i++ )
			{
				backend.PollReadbacks();
				if ( !reads.IsCompleted ) await Task.Delay( 10 );
			}
			Assert.IsTrue( reads.IsCompleted, "Both independent readbacks must complete after reusing the studio." );
			Assert.IsTrue( (await reads).All( x => x ) );
			foreach ( var bitmap in new[] { first, second } )
			{
				var pixels = bitmap.GetPixels();
				var center = pixels[bitmap.Height / 2 * bitmap.Width + bitmap.Width / 2];
				Assert.IsTrue( center.a > 0.9f && center.r + center.g + center.b > 0.1f, $"Expected a lit model, got {center}." );
				Assert.IsTrue( pixels[0].a < 0.05f, "Background remains transparent." );
			}
			Assert.AreEqual( errorsBefore, backend.ValidationErrors );
		}
		finally
		{
			cancellation.Cancel();
		}
	}

	[TestMethod]
	public void ClosingOneContextDoesNotReleaseAnotherContextsStudio()
	{
		var first = CreateContext();
		var second = CreateContext();
		try
		{
			using ( new GlobalContext.GlobalContextScope( first ) ) first.ModelThumbnails = new ModelThumbnailRenderer();
			using ( new GlobalContext.GlobalContextScope( second ) ) second.ModelThumbnails = new ModelThumbnailRenderer();
			var firstScene = first.ModelThumbnails.Scene;
			var secondScene = second.ModelThumbnails.Scene;

			using ( new GlobalContext.GlobalContextScope( first ) ) first.Reset();

			Assert.IsFalse( firstScene.IsValid );
			Assert.IsTrue( secondScene.IsValid );
			Assert.AreSame( secondScene, second.ModelThumbnails.Scene );
		}
		finally
		{
			using ( new GlobalContext.GlobalContextScope( first ) ) first.Shutdown();
			using ( new GlobalContext.GlobalContextScope( second ) ) second.Shutdown();
		}
	}

	[TestMethod]
	public async Task PrefabThumbnailCameraRenderAsyncCompletesWithoutSyncReadback()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var backend = (BorealisVulkanRenderBackend)RenderBackend.Default;
		var errorsBefore = backend.ValidationErrors;
		var readbacksBefore = Sandbox.Rendering.RenderSync.Readbacks;

		var model = Model.Load( "models/dev/box.vmdl" );
		Assert.IsNotNull( model );

		PrefabFile prefab;
		var authoring = Scene.CreateEditorScene();
		try
		{
			using var scope = authoring.Push();
			var root = new GameObject( true, "TestEntity" );
			root.AddComponent<ModelRenderer>();
			var camGo = new GameObject( true, "ThumbnailCamera" );
			camGo.Parent = root;
			camGo.LocalRotation = new Angles( 20, 225, 0 );
			var cam = camGo.AddComponent<ThumbnailCamera>();
			cam.FieldOfView = 25.0f;
			cam.FitToBounds = true;
			prefab = new PrefabFile { RootObject = root.Serialize() };
			prefab.RegisterWeakResourceId( $"test_thumbnail_{System.Guid.NewGuid():N}.prefab" );
		}
		finally
		{
			authoring.Destroy();
		}

		using var cancellation = new System.Threading.CancellationTokenSource( System.TimeSpan.FromSeconds( 15 ) );
		var task = prefab.RenderThumbnailAsync( new Resource.ThumbnailOptions { Width = 128, Height = 128, IsRuntime = true }, model, renderSize: new Vector2( 256, 256 ), cancellation: cancellation.Token );

		for ( int i = 0; i < 300 && !task.IsCompleted; i++ )
		{
			ThumbnailRenderQueue.Shared.Tick();
			backend.PollReadbacks();
			if ( !task.IsCompleted ) await Task.Delay( 10 );
		}

		Assert.IsTrue( task.IsCompleted, "Async prefab thumbnail render must complete via ThumbnailRenderQueue and PollReadbacks." );
		using var bitmap = await task;
		Assert.IsNotNull( bitmap );
		Assert.AreEqual( 128, bitmap.Width );
		Assert.AreEqual( 128, bitmap.Height );

		var pixels = bitmap.GetPixels();
		var center = pixels[bitmap.Height / 2 * bitmap.Width + bitmap.Width / 2];
		Assert.IsTrue( center.a > 0.9f && center.r + center.g + center.b > 0.1f, $"Expected a lit model, got {center}." );
		Assert.IsTrue( pixels[0].a < 0.05f, "Background remains transparent." );
		Assert.AreEqual( readbacksBefore, Sandbox.Rendering.RenderSync.Readbacks, "Async prefab thumbnail must not perform a synchronous GPU readback." );
		Assert.AreEqual( errorsBefore, backend.ValidationErrors );
	}
}
