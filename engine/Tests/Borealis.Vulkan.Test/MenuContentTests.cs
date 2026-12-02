using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Sandbox;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Content the engine finds on the rest of its GAME search path (<see cref="ContentFiles.Fallbacks"/>): the
/// <c>sbox_props</c> foliage models the menu's cloud dependencies compile into its assets (<c>addons/menu/Assets</c>), which
/// games load by path, draw.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MenuContentTests : RenderGpuTest
{
	const int Width = 160, Height = 160;

	/// <summary>
	/// Every <c>models/sbox_props</c> shrub and tree the menu's assets have loads from the game's content and draws pixels.
	/// </summary>
	[TestMethod]
	public void MenuFoliageModelsDraw()
	{
		var content = ContentFiles.FindGame();
		var menu = content.Fallbacks.FirstOrDefault( x => x.EndsWith( Path.Combine( "menu", "Assets" ), StringComparison.OrdinalIgnoreCase ) );
		var props = menu is null ? null : Path.Combine( menu, "models", "sbox_props" );
		var foliage = props is null ? [] : new[] { "shrubs", "trees" }.Select( x => Path.Combine( props, x ) ).Where( Directory.Exists ).ToArray();
		if ( foliage.Length == 0 ) Missing.Content( "The menu's sbox_props foliage models aren't built" );

		var models = foliage.SelectMany( x => Directory.EnumerateFiles( x, "*.vmdl_c", SearchOption.AllDirectories ) )
			.Select( x => Path.GetRelativePath( menu, x ).Replace( '\\', '/' )[..^2] )
			.Order( StringComparer.OrdinalIgnoreCase )
			.ToArray();
		CollectionAssert.Contains( models, "models/sbox_props/trees/oak/tree_oak_big_a.vmdl" );

		using var backend = new BackendDevice( Device, content );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Menu content test" );
			foreach ( var path in models )
			{
				var mesh = backend.LoadModel( path );
				Assert.IsNotNull( mesh, $"{path} loads from the game's content" );

				var world = new RenderWorld();
				world.Lighting.SunShadowCascades = 0;
				world.Add( new MeshObject( mesh, Transform.Zero ) );

				var view = new RenderView { Name = "Menu content test", FieldOfView = 60, ClearColor = new Color( 1, 0, 1 ), Viewport = new Rect( 0, 0, Width, Height ) };
				var size = mesh.Bounds.Size.Length;
				view.Rotation = Rotation.From( 15, 30, 0 );
				view.Position = mesh.Bounds.Center - view.Rotation.Forward * size * 1.2f;
				view.ZNear = size * 0.05f;
				view.ZFar = size * 10;

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

				// Pixels (RGBA16F) that aren't the magenta clear
				var drawn = 0;
				for ( int i = 0; i + 8 <= pixels.Length; i += 8 )
				{
					var r = (float)BitConverter.ToHalf( pixels, i );
					var g = (float)BitConverter.ToHalf( pixels, i + 2 );
					var b = (float)BitConverter.ToHalf( pixels, i + 4 );
					if ( MathF.Abs( r - 1 ) + g + MathF.Abs( b - 1 ) > 0.05f ) drawn++;
				}

				Assert.IsTrue( drawn > Width * Height / 200, $"{path} drew {drawn} pixels" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
