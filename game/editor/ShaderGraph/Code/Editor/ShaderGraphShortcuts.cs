using Sandbox.UI;
using System.Linq;

namespace Editor.ShaderGraph;

internal static class ShaderGraphShortcuts
{
	/// <summary>
	/// Returns true when a text input control already handled the event (for example a <see cref="TextEntry"/> inside
	/// a popup bubbling through <see cref="Popup.PopupSource"/>) or currently owns focus within <paramref name="scope"/>.
	/// </summary>
	internal static bool IsTextInputActive( Panel scope, ButtonEvent e )
	{
		if ( e.StopPropagation ) return true;
		if ( scope is null ) return false;
		return scope.Descendants.Any( p => p.HasFocus && (p is TextEntry || p.AcceptsImeInput) );
	}

	/// <summary>
	/// Only Save (<c>Ctrl+S</c> / <c>Ctrl+Shift+S</c>, without <c>Alt</c>/<c>AltGr</c>) runs while text input is active,
	/// matching <see cref="ShaderGraphWindow"/> committing pending inspector text on save.
	/// </summary>
	internal static bool AllowDuringTextInput( ButtonEvent e ) =>
		e.HasCtrl && !e.HasAlt && e.Button == "s";
}
