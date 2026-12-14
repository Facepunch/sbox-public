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
	internal static bool DynamicTypeLibrary => true;

	internal static Panel CreateMarkupPanel( string name ) => Current.TypeLibrary.Create<Panel>( name, false );

	internal static Func<IUIContext> GetCurrent;
	internal static Func<IUIContext> GetGame;
	internal static Func<IUIContext> GetMenu;
	internal static IUIContext Current => GetCurrent();
	internal static IUIContext Game => GetGame();
	internal static IUIContext Menu => GetMenu();
	internal static IDisposable MenuScope() => new TaskContextScope( Menu );
	internal static IDisposable GameScope() => new TaskContextScope( Game );
}
