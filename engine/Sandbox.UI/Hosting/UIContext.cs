using Sandbox.Internal;

namespace Sandbox.UI;

internal interface IUIContext
{
	TypeLibrary TypeLibrary { get; }
	BaseFileSystem FileMount { get; }
	UISystem UISystem { get; }
}

[SkipHotload]
internal static class UIContext
{
	// Compiled desktop apps don't need the game's member catalog, serializers or dynamic type discovery.
	[System.Diagnostics.CodeAnalysis.FeatureSwitchDefinition( "Sandbox.UI.DynamicTypeLibrary" )]
	internal static bool DynamicTypeLibrary => !AppContext.TryGetSwitch( "Sandbox.UI.DynamicTypeLibrary", out var enabled ) || enabled;

	internal static Panel CreateMarkupPanel( string name )
	{
		if ( DynamicTypeLibrary )
		{
			var panel = Current.TypeLibrary.Create<Panel>( name, false );
			if ( panel is not null ) return panel;
			// On-demand hosts may not have constructed a label yet. Plain text still needs one.
			return string.Equals( name, "label", StringComparison.OrdinalIgnoreCase ) || string.Equals( name, "text", StringComparison.OrdinalIgnoreCase ) ? new Label() : null;
		}
		// Compiled components use OpenElement<T>. These tags deliberately denote plain boxes/text;
		// treating an unknown control as a box would silently lose its behavior.
		return name?.ToLowerInvariant() switch
		{
			"label" or "text" => new Label(),
			"panel" or "div" or "p" or "span" or "section" or "article" or "header" or "footer" or "main" or "nav" or "aside" => new Panel(),
			_ => throw new NotSupportedException( $"Compiled UI cannot create control '{name}' by name. Use a typed Razor component or OpenElement<T>." )
		};
	}

	internal static Func<IUIContext> GetCurrent;
	internal static Func<IUIContext> GetGame;
	internal static Func<IUIContext> GetMenu;
	internal static IUIContext Current => GetCurrent();
	internal static IUIContext Game => GetGame();
	internal static IUIContext Menu => GetMenu();
	internal static IDisposable MenuScope() => new TaskContextScope( Menu );
	internal static IDisposable GameScope() => new TaskContextScope( Game );
}
