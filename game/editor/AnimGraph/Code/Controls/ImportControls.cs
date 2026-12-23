using System.IO;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

[CustomEditor( typeof( float ), NamedEditor = "importscale" )]
sealed class ImportScale : PropertyPicker
{
	private static readonly (string Name, float Scale)[] Units =
	[
		("Inches", 1f),
		("Feet", 12f),
		("Meters", 39.37f),
		("Centimeters", 0.3937f),
		("Millimeters", 0.03937f)
	];

	public override bool IsWideMode => true;
	private readonly UI.NumberEntry _value;

	public ImportScale()
	{
		Style.ColumnGap = 4;
		_value = AddChild<UI.NumberEntry>();
		_value.Style.Width = Length.Percent( 38 );
	}

	public override void Rebuild() => _value.Property = Property;

	protected override string DisplayValue
	{
		get
		{
			var scale = Property.GetValue<float>();
			foreach ( var unit in Units )
				if ( scale.AlmostEqual( unit.Scale ) ) return unit.Name;
			return "Custom";
		}
	}

	protected override void Open() => Choose( "Units", Units.Select( unit =>
		new ChoicePopup.Choice( unit.Name, null, null, () => Commit( unit.Scale ) ) ) );
}

[CustomEditor( typeof( ClipDocument.AdditiveMode ) )]
internal sealed class AdditiveModeControl : UI.EnumControl
{
	public AdditiveModeControl() => ButtonGroupOptionCount = 0;
}

[CustomEditor( typeof( ClipDocument.MorphWeight ) )]
internal sealed class MorphWeightControl : BaseControl
{
	public override void Rebuild()
	{
		DeleteChildren( true );
		if ( !Property.TryGetAsObject( out var obj ) ) return;
		var name = obj.GetProperty( nameof( ClipDocument.MorphWeight.Morph ) );
		AddChild( CreateFor( name ) ).Style.FlexGrow = 1;
		var button = AddChild( new UI.Button( "", "arrow_drop_down" ) );
		button.Tooltip = "Choose a channel declared in the skeleton";
		button.AddEventListener( "onclick", () =>
		{
			for ( var owner = Property.Parent; owner != null; owner = owner.ParentProperty?.Parent )
			{
				if ( owner.Targets?.OfType<ClipDocument>().FirstOrDefault() is not { } document ) continue;
				_ = new ChoicePopup( button, "Choose a channel", document.SourceFloatChannels.Select( channel =>
					new ChoicePopup.Choice( channel, null, null, () =>
					{
						name.Parent.NoteStartEdit( name );
						name.SetValue( channel );
						name.Parent.NoteFinishEdit( name );
					} ) ).ToArray() );
				break;
			}
		} );
		AddChild( CreateFor( obj.GetProperty( nameof( ClipDocument.MorphWeight.Weight ) ) ) ).Style.Width = 110;
	}
}

[CustomEditor( typeof( string ), NamedEditor = "animgraph.source" )]
internal sealed class SourceFileControl : PropertyPicker
{
	private string[] _extensions;
	private string _path, _name;

	public override void Rebuild()
	{
		Property.TryGetAttribute<FilePathAttribute>( out var file );
		_extensions = file.Extension.Split( ',' );
		Button.Icon = "folder_open";
	}

	protected override string DisplayValue
	{
		get
		{
			var path = Property.GetValue<string>();
			if ( _name != null && path == _path ) return _name;
			_path = path;
			Button.Tooltip = path;
			return _name = string.IsNullOrEmpty( path ) ? "Choose source file…" : Path.GetFileName( path );
		}
	}

	protected override async void Open()
	{
		if ( PanelWindow.FromPanel( this ) is not { } window ) return;
		var start = AssetSystem.FindByPath( _path )?.AbsolutePath ?? Project.Current.GetAssetsPath();
		var path = await window.PickOpenFile( start, $"Animation source|{string.Join( ";", _extensions )}" );
		if ( IsValid && !string.IsNullOrEmpty( path ) ) SetFile( path );
	}

	protected override void OnDrop( PanelEvent e )
	{
		if ( e is not DropEvent drop || drop.Files.FirstOrDefault() is not { } path
			|| !_extensions.Contains( Path.GetExtension( path ).TrimStart( '.' ), StringComparer.OrdinalIgnoreCase ) ) return;
		drop.Action = UI.DropAction.Copy;
		drop.StopPropagation();
		if ( drop.IsDrop ) SetFile( path );
	}

	private void SetFile( string path ) => Commit( AssetSystem.FindByPath( path )?.RelativePath
		?? Path.GetRelativePath( Project.Current.GetAssetsPath(), path ).Replace( '\\', '/' ) );

	protected override void OnRightClick( MousePanelEvent e )
	{
		var menu = new UI.Menu();
		menu.AddOption( "Browse…", "folder_open", Open );
		menu.AddOption( "Clear", "clear", () => Commit( "" ) ).Enabled = !string.IsNullOrEmpty( _path );
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}
}
