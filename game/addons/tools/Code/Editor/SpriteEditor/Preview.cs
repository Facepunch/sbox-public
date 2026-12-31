using Sandbox.Rendering;

namespace Editor.SpriteEditor;

internal sealed class Preview : ScenePanel
{
	private readonly Window editor;
	internal readonly SpriteRenderer Renderer;

	internal Preview( Window editor )
	{
		this.editor = editor;
		Style.FlexGrow = 1;
		RenderScene = Scene.CreateEditorScene();
		using var scope = RenderScene.Push();
		var camera = new GameObject( true, "Camera" ).AddComponent<CameraComponent>();
		camera.Orthographic = true;
		camera.OrthographicHeight = 110;
		camera.BackgroundColor = Color.FromBytes( 32, 32, 32 );
		var sprite = new GameObject( true, "Sprite" );
		sprite.Flags |= GameObjectFlags.EditorOnly;
		Renderer = sprite.AddComponent<SpriteRenderer>();
		Renderer.Size = 100;
		Renderer.IsSorted = true;
		Renderer.WorldPosition = Vector3.Forward * 100;
	}

	internal void Refresh()
	{
		Renderer.Sprite = editor.Animation == null ? null : editor.Sprite;
		if ( editor.Animation != null ) Renderer.PlayAnimation( editor.Animation.Name );
		Renderer.PlaybackSpeed = editor.Playing ? 1 : 0;
	}

	internal static FilterMode Filter( int filter ) => filter switch
	{
		0 => FilterMode.Point,
		1 => FilterMode.Bilinear,
		3 => FilterMode.Anisotropic,
		_ => FilterMode.Trilinear
	};

	public override void Tick()
	{
		base.Tick();
		using var scope = RenderScene.Push();
		Renderer.TextureFilter = Filter( editor.Filter );
		RenderScene.EditorTick( RealTime.Now, RealTime.Delta );
		if ( editor.Animation is not { } animation || editor.FrameCount == 0 ) return;
		if ( Renderer.Texture is { Width: > 0, Height: > 0 } texture )
		{
			var offset = new Vector2( 0.5f ) - animation.Origin;
			float unit = 100f / Math.Max( texture.Width, texture.Height );
			Renderer.WorldPosition = new Vector3( 100, offset.x * texture.Width * unit, offset.y * texture.Height * unit );
		}
		if ( editor.Playing && animation.LoopMode == Sprite.LoopMode.None && editor.Frame >= editor.FrameCount - 1 )
			editor.TogglePlay();
	}

	public override void OnDraw( Painter painter )
	{
		// Blank frames may be serialized with no texture. Only draw the scene for populated frames.
		if ( Renderer.Texture != null && editor.FrameCount > 0 ) base.OnDraw( painter );
		if ( editor.FrameCount == 0 ) return;
		var center = Box.Rect.Size / 2;
		using var scope = painter.Scope();
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.8f ), ScaleToScreen );
		painter.Line( center - Vector2.Right * 6, center + Vector2.Right * 6 );
		painter.Line( center - Vector2.Down * 6, center + Vector2.Down * 6 );
	}

	public override void OnDeleted()
	{
		RenderScene?.Destroy();
		base.OnDeleted();
	}
}
