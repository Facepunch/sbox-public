using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;
using Sandbox.UI;

namespace MenuProject.Menus;

/// <summary>
/// Put this on a panel and it shows up in the main menu list in the settings. The title can be a localization
/// token (<c>#menu.menus.minimal</c>). Set <see cref="CustomBackground"/> if the menu draws its own background.
/// </summary>
[AttributeUsage( AttributeTargets.Class )]
public sealed class AlternativeMenuAttribute : Attribute
{
	public string Id { get; }
	public string Title { get; }

	/// <summary>The menu draws its own background, so the game's backdrop isn't shown.</summary>
	public bool CustomBackground { get; set; }

	public AlternativeMenuAttribute( string id, string title )
	{
		Id = id;
		Title = title;
	}
}

public static class MenuRegistry
{
	public const string Original = "original";

	[MenuConVar( "menu_style", Saved = true )]
	public static string Current { get; set; } = Original;

	public static IEnumerable<AlternativeMenuAttribute> All =>
		MenuUtility.TypeLibrary.GetTypesWithAttribute<AlternativeMenuAttribute>( false )
			.Select( x => x.Attribute )
			.OrderBy( x => x.Title );

	/// <summary>An alternative menu is selected, and it still exists.</summary>
	public static bool UseCustom => Current != Original && All.Any( x => x.Id == Current );

	/// <summary>The selected menu replaces the game's backdrop with its own.</summary>
	public static bool HasCustomBackground => All.Any( x => x.Id == Current && x.CustomBackground );

	public static Panel Create( string id )
	{
		var found = MenuUtility.TypeLibrary.GetTypesWithAttribute<AlternativeMenuAttribute>( false )
			.FirstOrDefault( x => x.Attribute.Id == id );

		return found.Type?.Create<Panel>();
	}
}
