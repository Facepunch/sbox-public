using System.Collections.Concurrent;
using Sandbox.MovieMaker;
using Sandbox.Rendering;
using Sandbox.Utility;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Editor.MovieMaker;

#nullable enable

/// <summary>
/// Renders frames from a <see cref="Session"/> to a <see cref="Pixmap"/> / <see cref="Bitmap"/> / <see cref="Texture"/>.
/// </summary>
public sealed class SessionRenderer
{
	private readonly Session _session;
	private readonly ConcurrentQueue<Action> _nextFrameActions = new();
	private Task? _renderTask;

	public bool IsRendering => _renderTask is { IsCompleted: false };

	public SessionRenderer( Session session )
	{
		_session = session;
	}

	public void Frame()
	{
		var count = _nextFrameActions.Count;

		while ( count-- > 0 && _nextFrameActions.TryDequeue( out var next ) )
		{
			next();
		}
	}

	private readonly struct NextFrameTask( SessionRenderer renderer ) : INotifyCompletion
	{
		public NextFrameTask GetAwaiter() => this;
		public bool IsCompleted => false;
		public void GetResult() { }

		public void OnCompleted( Action continuation )
		{
			renderer._nextFrameActions.Enqueue( continuation );
		}
	}

	private NextFrameTask NextFrame() => new NextFrameTask( this );

	public delegate Task FrameCallback( MovieTime time, byte[] pixels, CancellationToken ct );

	public async Task RenderAsync( MovieTimeRange timeRange, VideoExportConfig config, FrameCallback onFrame,
		CancellationToken ct = default )
	{
		lock ( this )
		{
			_renderTask = RenderCoreAsync( timeRange, config, onFrame, ct );
		}

		try
		{
			await _renderTask;
		}
		finally
		{
			lock ( this )
			{
				_renderTask = null;
			}
		}
	}

	private async Task RenderCoreAsync( MovieTimeRange timeRange, VideoExportConfig config, FrameCallback onFrame, CancellationToken ct )
	{
		if ( _renderTask is { } prevTask )
		{
			try
			{
				await prevTask;
			}
			catch ( TaskCanceledException )
			{
				//
			}
		}

		var frameCount = timeRange.Duration.GetFrameCount( config.FrameRate );

		using var captureCamera = new SceneCamera( "Video Export Camera" );

		using var subFrameTex = Texture.CreateRenderTarget()
			.WithFormat( ImageFormat.RGBA16161616 )
			.WithSize( config.Resolution.x, config.Resolution.y )
			.WithMSAA( config.MultisampleAmount )
			.Create( "VideoExportSubFrame" );

		var subFrameCount = config.SubFramesPerFrame;

		using var accumulatedTex = subFrameCount > 1
			? Texture.Create( config.Resolution.x, config.Resolution.y, ImageFormat.RGBA32323232F )
				.WithName( "VideoExportAccumulated" )
				.WithUAVBinding()
				.WithGPUOnlyUsage()
				.Finish()
			: null;

		var framePixels = new byte[config.Resolution.x * config.Resolution.y * 4];

		var exposureFraction = (int)config.Exposure / 360f;
		var exposureStart = 0.5f - exposureFraction * 0.5f;
		var exposureEnd = 0.5f + exposureFraction * 0.5f;

		var accumulate = new ComputeShader( "shaders/moviemaker/moviemaker_accumulate_cs.shader" );

		if ( subFrameCount > 1 )
		{
			var multisampleCount = subFrameTex.SampleCount;
			accumulate.Attributes.Set( "Subframe", subFrameTex );
			accumulate.Attributes.Set( "Accumulated", accumulatedTex );
			accumulate.Attributes.Set( "SampleCount", multisampleCount );
			accumulate.Attributes.Set( "InvFrames", 1f / (subFrameCount * multisampleCount) );
		}

		var alphaDivide = new ComputeShader( "shaders/moviemaker/moviemaker_alphadivide_cs.shader" );

		alphaDivide.Attributes.Set( "Accumulated", accumulatedTex );

		_session.PlayheadTime = timeRange.Start;

		var prevTime = timeRange.Start;

		Task? prevFrameTask = null;

		using var _ = StartExport();

		MovieTime nextTime = default;
		MovieTime deltaTime = default;

		var isWarmup = true;

		var scene = _session.Player.Scene;

		using var startUpdateHook = scene.AddHook( GameObjectSystem.Stage.StartUpdate, -1_000, () =>
		{
			_session.PlayheadTime = nextTime;
			_session.Editor?.TimelinePanel?.Timeline.PanToPlayheadTime();
		}, nameof( SessionRenderer ), "StartUpdate" );

		using var finishUpdateHook = scene.AddHook( GameObjectSystem.Stage.FinishUpdate, 1_000, () =>
		{
			BeforeRenderFrame( captureCamera, config, deltaTime );

			// Render a (sub)frame!

			captureCamera.RenderToTexture( subFrameTex, null, new ViewSetup
			{
				Time = (float)nextTime.TotalSeconds
			} );

			if ( !isWarmup && subFrameCount > 1 )
			{
				accumulate.Dispatch( subFrameTex.Width, subFrameTex.Height, 1 );
			}
		}, nameof( SessionRenderer ), "FinishUpdate" );

		for ( var i = -1; i < frameCount; i++ )
		{
			if ( ct.IsCancellationRequested ) return;

			isWarmup = i < 0;

			if ( !isWarmup && subFrameCount > 1 )
			{
				accumulatedTex!.Clear( new Color( 0f, 0f, 0f, 0f ) );
			}

			var frameTime = timeRange.Start + (isWarmup ? 0 : MovieTime.FromFrames( i, config.FrameRate ));

			for ( var j = 0; j < (isWarmup ? config.WarmupFrameCount : subFrameCount); ++j )
			{
				await NextFrame();

				var subFrameFraction = isWarmup ? 0f : (float)j / subFrameCount;
				var subFrameTime = MathX.Lerp( exposureStart, exposureEnd, subFrameFraction ) / config.FrameRate;

				nextTime = frameTime + MovieTime.FromSeconds( subFrameTime );
				deltaTime = nextTime - prevTime;

				scene.EditorTick( (float)nextTime.TotalSeconds, (float)deltaTime.TotalSeconds );

				prevTime = nextTime;
			}

			if ( isWarmup ) continue;

			// Need to divide by alpha to convert from premultiplied

			if ( subFrameCount > 1 )
			{
				alphaDivide.Dispatch( subFrameTex.Width, subFrameTex.Height, 1 );
			}

			// Have to wait for prev frame to finish writing, since it'll be using framePixels

			if ( prevFrameTask is not null )
			{
				await prevFrameTask;
			}

			// Grab the frame from the GPU and add it to the video writer

			var frameSourceTex = subFrameCount > 1 ? accumulatedTex! : subFrameTex;

			frameSourceTex.GetPixels( (0, 0, frameSourceTex.Width, frameSourceTex.Height), 0, 0,
				MemoryMarshal.Cast<byte, Color32>( framePixels.AsSpan() ),
				ImageFormat.RGBA8888, (frameSourceTex.Width, frameSourceTex.Height) );

			prevFrameTask = onFrame.Invoke( frameTime, framePixels, ct );
		}

		if ( prevFrameTask is not null )
		{
			await prevFrameTask;
		}
	}

	private IDisposable StartExport()
	{
		var editorSession = _session.Player.Scene.Editor as SceneEditorSession;
		var wasUpdating = editorSession?.ShouldUpdate;

		editorSession?.ShouldUpdate = false;

		return DisposeAction.Create( () =>
		{
			editorSession?.ShouldUpdate = wasUpdating!.Value;
		} );
	}

	private void BeforeRenderFrame( SceneCamera captureCamera, VideoExportConfig config, MovieTime deltaTime )
	{
		if ( _session.Player.Scene.Camera is { } camera )
		{
			// Update camera

			var aspect = (float)config.Resolution.x / config.Resolution.y;

			camera.UpdateSceneCamera( captureCamera );

			captureCamera.Size = config.Resolution.x;
			captureCamera.FieldOfView = camera.FovAxis == CameraComponent.Axis.Vertical
				? Screen.CreateVerticalFieldOfView( camera.FieldOfView, aspect )
				: camera.FieldOfView;
		}
	}
}

partial class Session
{
	public SessionRenderer Renderer { get; }
}
