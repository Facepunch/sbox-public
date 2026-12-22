using Sandbox.UI;

namespace Sandbox;

/// <summary>A building piece's icon from <see cref="BuilderThumbnails"/>; a new material keeps the old render up until it's ready.</summary>
public sealed class BuilderThumbnail : Panel
{
	[Parameter] public string Data { get; set; }
	[Parameter] public Material PreviewMaterial { get; set; }

	BuilderCatalog.Piece piece;
	Material material;
	Texture shown;
	int request;

	public bool IsReady { get; private set; }

	protected override void OnParametersSet()
	{
		base.OnParametersSet();

		var parts = (Data ?? "").Split( '|', 2 );
		piece = BuilderCatalog.Find( parts[0] );
		IsReady = piece is null || shown is not null;
		material = PreviewMaterial;
		if ( material is null && piece is not null ) LoadMaterial( parts.Length == 2 ? parts[1] : BuilderCatalog.DefaultMaterial );
	}

	async void LoadMaterial( string path )
	{
		int version = ++request;
		var loaded = await BuilderSpawner.LoadMaterial( path );
		if ( !IsValid || version != request || PreviewMaterial is not null ) return;

		material = loaded;
	}

	public override void Tick()
	{
		base.Tick();

		// Asked each frame it's on screen, which keeps its icon from being let go
		if ( piece is null || !IsVisible ) return;

		var texture = BuilderThumbnails.Get( piece, material );
		if ( texture == shown ) return;

		shown = texture;
		Style.SetBackgroundImage( texture );
		IsReady = texture is not null;
	}
}
