#if PANEL_WIDGETS
using Editor;

namespace EditorTests.Widgets;

/// <summary>
/// <see cref="WidgetTest"/> for menus: submenus open as soon as they're pointed at.
/// </summary>
public abstract class MenuTest : WidgetTest
{
	float _submenuDelay;

	[TestInitialize]
	public void SetUpMenus()
	{
		_submenuDelay = Menu.SubmenuDelay;
		Menu.SubmenuDelay = 0;
	}

	[TestCleanup]
	public void TearDownMenus() => Menu.SubmenuDelay = _submenuDelay;

	private protected static Vector2 Middle( Menu menu, Option option ) => menu.RectOf( option ).Center;

	private protected static void Point( Menu menu, Option option )
	{
		Move( menu, Middle( menu, option ) );
		WidgetInput.Frame();
	}

	private protected static void Click( Menu menu, Option option )
	{
		Point( menu, option );
		Press( menu, Middle( menu, option ) );
		Release( menu, Middle( menu, option ) );
		PostedEvents.Flush();
	}
}
#endif
