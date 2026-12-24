using Borealis.Slang;
using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// The textures a material's inputs are packed into, for a <see cref="MaterialSheet"/>'s Textures view, as a table: each
/// with its format, size, mips and memory as compiled and an opaque thumbnail that opens a view of it by channel, then a
/// row per input with the channels it fills (<see cref="MaterialTextureSlot"/>), so every input is edited where it lands.
/// </summary>
[StyleSheet.Inline( "materialpacks", Styles )]
public sealed class MaterialPacks : Panel
{
	const string Styles = """
		MaterialPacks { flex-direction: column; flex-shrink: 0; }

		MaterialPacks .columns, MaterialPacks .head
		{
			flex-direction: row;
			align-items: center;
			flex-shrink: 0;
			padding: 0px 8px 0px 8px;
		}

		MaterialPacks .columns { height: 22px; color: #7a7a7a; font-size: 11px; background-color: #262626; border-bottom: 1px solid #1a1a1a; }
		MaterialPacks .columns > .name { padding-left: 40px; }
		MaterialPacks .head { height: 40px; background-color: #303030; border-top: 1px solid #383838; border-bottom: 1px solid #1c1c1c; }

		MaterialPacks .name { flex-grow: 1; flex-shrink: 1; min-width: 0px; white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
		MaterialPacks .head > .name { font-weight: 600; color: #e6e6e6; }
		MaterialPacks .number { flex-shrink: 0; justify-content: flex-end; text-align: right; font-family: Roboto Mono; font-size: 11px; white-space: nowrap; }
		MaterialPacks .head > .number { color: #d6d6d6; }
		MaterialPacks .format { width: 64px; }
		MaterialPacks .size { width: 84px; }
		MaterialPacks .mips { width: 44px; }
		MaterialPacks .memory { width: 70px; }
		MaterialPacks .number.waiting { color: #7a7a7a; }

		MaterialPacks .thumb
		{
			width: 32px;
			height: 32px;
			flex-shrink: 0;
			margin-right: 8px;
			background-color: #1e1e1e;
			border: 1px solid #1a1a1a;
			background-size: cover;
			background-position: center;
			cursor: pointer;
			pointer-events: all;

			&:hover { border-color: #8a8a8a; }
		}

		MaterialPacks .inputs { flex-direction: column; flex-shrink: 0; padding: 2px 0px 6px 0px; }
		MaterialPacks .input { flex-direction: row; flex-shrink: 0; }
		MaterialPacks .input > .channels { width: 48px; flex-shrink: 0; height: 26px; padding: 0px 0px 0px 14px; align-items: center; font-family: Roboto Mono; font-size: 11px; color: #8e8e8e; }
		MaterialPacks .input > MaterialTextureSlot { flex-grow: 1; flex-shrink: 1; min-width: 0px; }
		MaterialPacks .input > MaterialTextureSlot > .line > .title { padding-left: 0px; }
		MaterialPacks .input > MaterialTextureSlot > .settings, MaterialPacks .input > MaterialTextureSlot > MaterialTextureViewer { margin-left: 0px; }

		MaterialPacks .total { flex-direction: row; align-items: center; height: 24px; flex-shrink: 0; padding: 0px 8px; color: #8e8e8e; border-top: 1px solid #383838; }
		MaterialPacks .total > .number { color: #d6d6d6; }
		""";

	/// <summary>What it shows.</summary>
	public MaterialSession Session { get; }

	sealed class PackPanels
	{
		public Panel Thumb, Section;
		public Sandbox.UI.Label Format, Size, Mips, Memory;
		public Texture Texture, Shown;
		public MaterialTextureViewer Viewer;
		public int TextureVersion = -1;
	}

	readonly List<PackPanels> _packs = new();
	Sandbox.UI.Label _count, _total;
	string _builtKey;
	int _seenVersion = -1;

	public MaterialPacks( MaterialSession session )
	{
		Session = session;
	}

	public override void Tick()
	{
		base.Tick();
		if ( !IsVisible || _seenVersion == Session.Version ) return;
		_seenVersion = Session.Version;

		var packs = Session.Packs;

		// Made again when the packs themselves change (a feature, the shader); otherwise their numbers are refreshed in place,
		// so an input's row (and its open settings) stays put through the compiles its edits cause
		var key = string.Join( ";", packs.Select( p => $"{p.Pack.Name}:{string.Join( ",", p.Pack.Channels.Select( c => $"{c.Channels}={string.Join( "+", c.Inputs )}" ) )}" ) );
		if ( key != _builtKey ) Build( packs, key );
		Refresh( packs );
	}

	void Build( IReadOnlyList<MaterialSession.PackState> packs, string key )
	{
		_builtKey = key;
		foreach ( var pack in _packs ) pack.Shown?.Dispose();
		_packs.Clear();
		DeleteChildren( true );

		var columns = AddChild<Panel>( "columns" );
		columns.AddChild<Sandbox.UI.Label>( "name" ).Text = "Texture";
		Column( columns, "format", "Format" );
		Column( columns, "size", "Size" );
		Column( columns, "mips", "Mips" );
		Column( columns, "memory", "Memory" );

		foreach ( var state in packs )
		{
			var panels = new PackPanels();
			var section = panels.Section = AddChild<Panel>( "pack" );
			section.Style.FlexDirection = FlexDirection.Column;

			var head = section.AddChild<Panel>( "head" );
			panels.Thumb = head.AddChild<Panel>( "thumb" );
			panels.Thumb.Tooltip = "View it by channel";
			var p = panels;
			panels.Thumb.AddEventListener( "onclick", () => SetViewerOpen( p, p.Viewer is null ) );

			head.AddChild<Sandbox.UI.Label>( "name" ).Text = PackName( state.Pack.Name );
			panels.Format = Column( head, "format", "" );
			panels.Size = Column( head, "size", "" );
			panels.Mips = Column( head, "mips", "" );
			panels.Memory = Column( head, "memory", "" );

			var inputs = section.AddChild<Panel>( "inputs" );
			foreach ( var channel in state.Pack.Channels )
			{
				for ( int i = 0; i < channel.Inputs.Count; i++ )
				{
					var input = channel.Inputs[i];
					var line = inputs.AddChild<Panel>( "input" );
					var channels = line.AddChild<Sandbox.UI.Label>( "channels" );
					channels.Text = ChannelsOf( channel, i );
					channels.Tooltip = channel.Inputs.Count > 1 ? $"Encoded with {channel.Algorithm} into {channel.Channels.ToUpperInvariant()}" : $"Fills {channel.Channels.ToUpperInvariant()}";

					// Named as its texture is (Color's colour input), it's that texture's Image
					var title = MaterialSheet.ShortTitle( PackName( state.Pack.Name ), MaterialSchema.DisplayName( input ), texture: true );
					var slot = new MaterialTextureSlot( Session, input, title == "Texture" ? "Image" : title ) { TitleWidth = 104 };
					line.AddChild( slot );
				}
			}

			_packs.Add( panels );
		}

		var total = AddChild<Panel>( "total" );
		_count = total.AddChild<Sandbox.UI.Label>( "name" );
		_total = Column( total, "memory", "" );
	}

	static Sandbox.UI.Label Column( Panel parent, string kind, string text )
	{
		var label = parent.AddChild<Sandbox.UI.Label>( "number" );
		label.AddClass( kind );
		label.Text = text;
		return label;
	}

	void Refresh( IReadOnlyList<MaterialSession.PackState> packs )
	{
		long total = 0;
		var made = 0;
		for ( int i = 0; i < packs.Count && i < _packs.Count; i++ )
		{
			var state = packs[i];
			var panels = _packs[i];
			var texture = state.Texture;
			panels.Section.Tooltip = state.Path;

			if ( panels.Texture != texture || panels.TextureVersion != Session.TextureVersion )
			{
				panels.TextureVersion = Session.TextureVersion;
				panels.Texture = texture;
				panels.Shown?.Dispose();
				panels.Shown = MaterialTextureView.Make( texture, MaterialTextureView.Channel.Rgb, 64 );
				panels.Thumb.Style.BackgroundImage = panels.Shown;
				if ( panels.Viewer is not null ) panels.Viewer.Texture = texture;
			}

			var waiting = texture is null;
			foreach ( var label in new[] { panels.Format, panels.Size, panels.Mips, panels.Memory } ) label.SetClass( "waiting", waiting );

			if ( waiting )
			{
				panels.Format.Text = state.Pack.Format;
				panels.Size.Text = state.Path is null ? "not made" : "compiling";
				panels.Mips.Text = "";
				panels.Memory.Text = "";
				continue;
			}

			var bytes = MaterialSession.TextureBytes( texture );
			total += bytes;
			made++;
			panels.Format.Text = texture.ImageFormat.ToString();
			panels.Size.Text = $"{texture.Width}×{texture.Height}";
			panels.Mips.Text = texture.Mips.ToString();
			panels.Memory.Text = MaterialSession.FormatBytes( bytes );
		}

		_count.Text = made == packs.Count ? $"{packs.Count} textures" : $"{packs.Count} textures, {packs.Count - made} not made";
		_total.Text = MaterialSession.FormatBytes( total );
	}

	void SetViewerOpen( PackPanels panels, bool open )
	{
		panels.Viewer?.Delete( true );
		panels.Viewer = null;
		if ( !open || panels.Texture is null ) return;

		panels.Viewer = new MaterialTextureViewer { Texture = panels.Texture, OnClose = () => SetViewerOpen( panels, false ) };
		panels.Section.AddChild( panels.Viewer );
		panels.Section.SetChildIndex( panels.Viewer, 1 );
	}

	/// <summary>
	/// The channels an input fills: the pack's, or for inputs encoded together its own part of them, from the encoding's
	/// name (<c>HemiOctIsoRoughness_RG_B</c>: the normal in RG, the roughness in B).
	/// </summary>
	static string ChannelsOf( MaterialSchema.PackChannel channel, int input )
	{
		if ( channel.Inputs.Count > 1 && channel.Algorithm is { } algorithm )
		{
			var parts = algorithm.Split( '_' );
			var tail = parts.Skip( parts.Length - channel.Inputs.Count ).ToArray();
			if ( parts.Length > channel.Inputs.Count && tail.All( t => t.Length > 0 && t.All( c => "RGBArgba".Contains( c ) ) ) ) return tail[input].ToUpperInvariant();
		}

		return channel.Channels.ToUpperInvariant();
	}

	/// <summary>A pack's name for the UI: <c>g_tColor</c> is Color.</summary>
	static string PackName( string name ) => MaterialSchema.DisplayName( name.StartsWith( "g_t", StringComparison.Ordinal ) ? name[3..] : name );

	public override void OnDeleted()
	{
		base.OnDeleted();
		foreach ( var pack in _packs ) pack.Shown?.Dispose();
		_packs.Clear();
	}
}
