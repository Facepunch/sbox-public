using NativeEngine;
using System;
using Sandbox.Rendering;
using Sandbox.UI;

namespace EngineTests;

/// <summary>
/// EarlyUI's migration rule, rendered: a ScreenPanel timed <see cref="ScreenPanel.RenderTiming.BeforePostProcess"/> draws over the
/// finished frame, after bloom, exposure and the tonemap, so they leave it as drawn (no bloom spills around it), and under the
/// AfterPostProcess stage, so a colour grade there applies to it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EarlyUIOrderTests
{
	const int Size = 64;

	// The panel's colour, and where it is: the middle half of the target
	static readonly Color32 Patch = new( 230, 60, 20 );

	[TestMethod]
	public void ABeforePostProcessPanelIsGradedButNotTonemappedOrBloomed()
	{
		TestGraphics.Require();
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "early ui" );
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.BackgroundColor = Color.Black;
			camera.ClearFlags = ClearFlags.All;
			camera.IsMainCamera = true;
			camera.AutoExposure.Enabled = false;
			var tonemap = camera.GameObject.Components.Create<Tonemapping>();
			tonemap.Mode = Tonemapping.TonemappingMode.ACES;
			var bloom = camera.GameObject.Components.Create<Bloom>();
			bloom.Strength = 4;
			var grade = camera.GameObject.Components.Create<ColorAdjustments>();

			// A bright patch on the dark frame, drawn by a panel timed before post processing
			var screen = scene.CreateObject().Components.Create<ScreenPanel>();
			screen.Timing = ScreenPanel.RenderTiming.BeforePostProcess;
			screen.TargetCamera = camera;
			var patch = new Panel();
			patch.Style.Position = PositionMode.Absolute;
			patch.Style.Left = Length.Percent( 25 );
			patch.Style.Top = Length.Percent( 25 );
			patch.Style.Width = Length.Percent( 50 );
			patch.Style.Height = Length.Percent( 50 );
			patch.Style.BackgroundColor = Patch;
			screen.GetPanel().AddChild( patch );

			Color32[] Render( float saturation )
			{
				grade.Saturation = saturation;
				Color32[] pixels = null;
				for ( var i = 0; i < 5; i++ )
				{
					EngineGlobal.SourceEnginePanelAppFrame();
					Application.FrameCount++;
					scene.GameTick( 1.0 / 60 );
					scene.PreRender();
					scene.PreCameraRender();

					// Laid out on the target, as a window lays its panels out on itself (no screen here)
					var root = (RootPanel)screen.GetPanel();
					root.PreLayout( new Rect( 0, 0, Size, Size ) );
					root.Layout();
					root.BuildCommandList();
					var setup = new ViewSetup { EnablePostprocessing = true, EnableUI = true, EnableDebugOverlays = false };
					Assert.IsTrue( camera.RenderToTexture( target, setup ) );
					Graphics.FlushGPU();
					EngineLoop.DrainFrameEndDisposables();
					RenderTarget.EndOfFrame();
					EngineLoop.RunAsyncTasks();
					pixels = target.GetPixels();
				}

				return pixels;
			}

			static Color32 At( Color32[] pixels, int x, int y ) => pixels[y * Size + x];
			static string Show( Color32 c ) => $"({c.r},{c.g},{c.b})";

			// Ungraded, the panel keeps its colour in this 8-bit target, written through its sRGB view as the UI's CSS colour:
			// the tonemap ran before it. Beside it, the black frame has no bloom from it
			var plain = Render( 1 );
			var inside = At( plain, Size / 2, Size / 2 );
			Assert.IsTrue( Math.Abs( inside.r - Patch.r ) <= 3 && Math.Abs( inside.g - Patch.g ) <= 3 && Math.Abs( inside.b - Patch.b ) <= 3,
				$"the panel as drawn {Show( Patch )}, not tonemapped: {Show( inside )}" );
			var beside = At( plain, Size / 4 - 3, Size / 2 );
			Assert.IsTrue( beside.r <= 2 && beside.g <= 2 && beside.b <= 2, $"no bloom spills from the panel: {Show( beside )}" );

			// Graded at AfterPostProcess (saturation 0, in HSV: grey at the colour's value, its brightest channel), the panel is
			// that grey, not black: the grade draws over it
			var graded = At( Render( 0 ), Size / 2, Size / 2 );
			var value = Math.Max( Patch.r, Math.Max( Patch.g, Patch.b ) );
			Assert.IsTrue( Math.Abs( graded.r - value ) <= 3 && Math.Abs( graded.g - value ) <= 3 && Math.Abs( graded.b - value ) <= 3,
				$"the grade desaturates the panel to ({value},{value},{value}): {Show( graded )}" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			scene.Destroy();
		}
	}
}
