using UI = Sandbox.UI;

namespace Editor.RectEditor;

internal sealed class Properties : Panel
{
	private readonly UI.ControlSheet sheet;
	private Document document;
	private Document.Rectangle[] selection = [];
	private bool normalized;

	public Properties()
	{
		AddClass( "asset-properties" );
		sheet = AddChild<UI.ControlSheet>();
	}

	internal void Bind( Window window )
	{
		var current = window.Document;
		var settings = window.Settings;
		if ( document == current && normalized == settings.ShowNormalizedValues && current.SelectedRectangles.SequenceEqual( selection ) )
			return;

		document = current;
		normalized = settings.ShowNormalizedValues;
		selection = current.SelectedRectangles.ToArray();
		var target = GetTarget( settings );
		Action before = null;
		target.OnPropertyPreChange += _ => before = current.Capture( settings );
		target.OnPropertyChanged += property =>
		{
			current.Modified = true;
			if ( before != null ) window.RecordEdit( $"Edit {property.DisplayName}", before );
			before = null;
			current.OnModified();
		};
		sheet.Target = target.Where( p => p.Name != nameof( Settings.FastTextureSettings ) ).ToList();
		sheet.Rebuild();
	}

	private SerializedObject GetTarget( Settings settings )
	{
		if ( selection.Length == 0 ) return settings.GetSerialized();
		if ( selection.Length == 1 ) return selection[0].GetSerialized();

		var multi = new MultiSerializedObject();
		foreach ( var rectangle in selection ) multi.Add( rectangle.GetSerialized() );
		multi.Rebuild();
		return multi;
	}
}
