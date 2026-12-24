using Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Clipboard commands shared by the graph, state machine and event timeline.</summary>
internal static class GraphClipboard
{
	// Menus can paste the last editor copy. Keyboard paste supplies the system clipboard.
	private static string _text;

	public static void Copy( string kind, string json )
	{
		_text = $"{kind}:{json}";
		Sandbox.UI.Clipboard.SetText( _text );
	}

	public static bool CanPaste( string kind ) => _text?.StartsWith( kind, StringComparison.Ordinal ) == true
		&& _text.Length > kind.Length && _text[kind.Length] == ':';

	public static bool TryPaste( string kind, out string json )
	{
		json = CanPaste( kind ) ? _text[(kind.Length + 1)..] : null;
		return !string.IsNullOrEmpty( json );
	}

	public static void Bind( Panel panel, Action copy, Action cut, Action paste )
	{
		panel.AddEventListener( "copy", e => { e.StopPropagation(); copy(); } );
		panel.AddEventListener( "cut", e => { e.StopPropagation(); cut(); } );
		panel.AddEventListener( "paste", e =>
		{
			if ( e is not PasteEvent data ) return;
			e.StopPropagation();
			_text = data.ClipboardValue;
			paste();
		} );
	}
}
