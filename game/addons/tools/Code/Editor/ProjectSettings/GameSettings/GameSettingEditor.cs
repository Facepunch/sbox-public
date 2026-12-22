using Sandbox.DataModel;
using System.Globalization;

namespace Editor.ProjectSettingPages;

/// <summary>
/// A <see cref="GameSetting"/> as the property sheet edits it - only what its type uses, and its default as the right
/// control for that type.
/// </summary>
internal sealed class GameSettingEditor
{
	[Hide]
	readonly GameSetting setting;

	public GameSettingEditor( GameSetting setting )
	{
		this.setting = setting;
	}

	/// <summary>
	/// The convar it sets.
	/// </summary>
	[Title( "ConVar" )]
	public string Name { get => setting.Name; set => setting.Name = value; }

	/// <summary>
	/// What it's called in the menu.
	/// </summary>
	public string Title { get => setting.Title; set => setting.Title = value; }

	/// <summary>
	/// The tab it's on. Leave it empty to put it with the map and server settings.
	/// </summary>
	public string Group { get => setting.Group; set => setting.Group = value; }

	/// <summary>
	/// How it's picked.
	/// </summary>
	public GameSetting.Kind Type { get => setting.Type; set => setting.Type = value; }

	/// <summary>
	/// Whether it starts on.
	/// </summary>
	[Title( "Default" ), ShowIf( nameof( Type ), GameSetting.Kind.Toggle )]
	public bool DefaultOn { get => setting.Default.ToBool(); set => setting.Default = value ? "1" : "0"; }

	/// <summary>
	/// What it starts as.
	/// </summary>
	[Title( "Default" ), ShowIf( nameof( Type ), GameSetting.Kind.Number )]
	public float DefaultNumber { get => setting.Default.ToFloat(); set => setting.Default = value.ToString( CultureInfo.InvariantCulture ); }

	/// <summary>
	/// The lowest it goes.
	/// </summary>
	[ShowIf( nameof( Type ), GameSetting.Kind.Number )]
	public float Min { get => setting.Min; set => setting.Min = value; }

	/// <summary>
	/// The highest it goes.
	/// </summary>
	[ShowIf( nameof( Type ), GameSetting.Kind.Number )]
	public float Max { get => setting.Max; set => setting.Max = value; }

	/// <summary>
	/// What it moves in.
	/// </summary>
	[ShowIf( nameof( Type ), GameSetting.Kind.Number )]
	public float Step { get => setting.Step; set => setting.Step = value; }

	/// <summary>
	/// The choices, in order. Value is what the convar's set to.
	/// </summary>
	[ShowIf( nameof( Type ), GameSetting.Kind.Choice )]
	public List<GameSetting.Option> Options { get => setting.Options; set => setting.Options = value; }

	/// <summary>
	/// The value of the choice it starts on. The first if it doesn't match one.
	/// </summary>
	[Title( "Default" ), ShowIf( nameof( Type ), GameSetting.Kind.Choice )]
	public string DefaultChoice { get => setting.Default; set => setting.Default = value; }

	/// <summary>
	/// What it starts as.
	/// </summary>
	[Title( "Default" ), ShowIf( nameof( Type ), GameSetting.Kind.Text )]
	public string DefaultText { get => setting.Default; set => setting.Default = value; }
}
