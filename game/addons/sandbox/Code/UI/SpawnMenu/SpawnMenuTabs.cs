using Sandbox.UI;

namespace Sandbox;

internal static class SpawnMenuTabs
{
	internal static void PopulateTabs<T>( this TabPanel tabs )
	{
		if ( !tabs.IsValid() || tabs.Body.ChildrenCount > 0 ) return;

		tabs.TabBar.AutoHideText = false;

		var pageTypes = Game.TypeLibrary.GetTypes<T>()
			.Where( type => !type.IsAbstract && type.TargetType != typeof( BaseSpawnMenu ) )
			.OrderBy( type => type.Order )
			.ThenBy( type => LocalizedText.Resolve( type.Title ), StringComparer.CurrentCultureIgnoreCase );

		foreach ( var type in pageTypes )
		{
			var page = type.Create<Panel>();
			var tab = tabs.AddTab( type.Title, page, type.Icon );
			tab.UserData = page;

			if ( page is UtilityTab )
			{
				tab.Text = null;
				tab.Tooltip = type.Title;
				tab.Style.ColumnGap = 0;
			}
			else
			{
				tab.Tooltip = null;
			}

			if ( page is BaseSpawnMenu spawnPage )
				spawnPage.MenuTab = tab;
		}
	}
}
