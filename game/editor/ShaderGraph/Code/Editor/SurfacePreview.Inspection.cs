using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Threading.Tasks;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

internal sealed partial class SurfacePreview
{
	internal sealed partial class Viewport
	{
		private UI.Image before;
		private UI.Label readout;
		private float split;
		private int request;
		internal bool Comparing => before != null;
		internal bool Inspecting => readout != null;
		internal bool CanSample => RenderTexture.IsValid() && Current?.displayed != null;

		internal void EndInspection()
		{
			++request;
			readout?.Delete( true );
			readout = null;
			if ( Comparing )
			{
				// Window teardown detaches children before the viewport's OnDeleted.
				before.Parent?.Delete( true );
				before.Texture?.Dispose();
				before = null;
			}
			Style.Cursor = Current == null ? "default" : "grab";
		}

		/// <summary>Hold just one frame. Subsequent edits only render the live side.</summary>
		internal async Task Compare()
		{
			bool stop = Comparing;
			EndInspection();
			if ( stop || !CanSample ) return;
			var id = request;
			using var bitmap = await ReadBitmap( RenderTexture );
			if ( id != request || !IsValid ) return;
			var clip = Add.Panel( "comparison" );
			before = clip.AddChild<UI.Image>();
			before.Texture = bitmap.ToTexture( false );
			clip.Add.Label( "Before", "preview-progress" );
			clip.Add.Panel( "divider" );
			Style.Cursor = "ew-resize";
			SetSplit( 0.5f );
		}

		private void SetSplit( float fraction )
		{
			split = Math.Clamp( fraction, 0.02f, 0.98f );
			before.Parent.Style.Width = Length.Percent( split * 100 );
			before.Style.Width = Length.Percent( 100 / split );
		}

		internal void Inspect()
		{
			bool stop = Inspecting;
			EndInspection();
			if ( stop || !CanSample ) return;
			Style.Cursor = "crosshair";
			readout = Add.Label( "Click to sample linear RGBA and mesh normal", "pixel-readout" );
		}

		protected override async void OnClick( MousePanelEvent e )
		{
			if ( !Inspecting ) { base.OnClick( e ); return; }
			e.StopPropagation();
			try { await Sample( MousePosition ); }
			catch ( Exception error ) { if ( Inspecting ) readout.Text = error.Message; }
		}

		// Read back a single half-float texel on click. The displayed image has already
		// been tonemapped and cannot tell the user how bright a highlight really is.
		internal async Task Sample( Vector2 position )
		{
			if ( !CanSample || !Inspecting ) return;
			var id = ++request;
			var camera = Current.Camera;
			var ray = camera.ScreenPixelToRay( position );
			var hit = Current.Scene.SceneWorld.Trace.Ray( ray, camera.ZFar ).Run();
			using var texture = RenderLinear( camera, RenderTexture.Size );
			int x = Math.Clamp( (int)position.x, 0, texture.Width - 1 );
			int y = Math.Clamp( (int)position.y, 0, texture.Height - 1 );
			var result = new TaskCompletionSource<Color>( TaskCreationOptions.RunContinuationsAsynchronously );
			texture.GetPixelsAsync<Color.Rgba16>( pixels => result.SetResult( pixels[0].ToColor() ),
				ImageFormat.RGBA16161616F, (x, y, 1, 1) );
			var c = await result.Task;
			if ( id != request ) return;
			readout.Text = $"R {c.r:0.###}   G {c.g:0.###}   B {c.b:0.###}   A {c.a:0.###}";
			if ( hit.Hit )
				readout.Text += $"\nMesh normal   {hit.Normal.x:0.###}   {hit.Normal.y:0.###}   {hit.Normal.z:0.###}";
		}
	}
}
