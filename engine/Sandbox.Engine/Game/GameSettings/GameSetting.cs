namespace Sandbox.DataModel;

/// <summary>
/// A setting offered when setting up a new game: the convar it sets and how to show it. A game lists them in its
/// <see cref="GameSettingsConfig"/>, so a game can be set up without loading it.
/// </summary>
[Expose]
public class GameSetting
{
	/// <summary>
	/// How a setting is picked.
	/// </summary>
	public enum Kind
	{
		/// <summary>On or off.</summary>
		[Icon( "toggle_on" )] Toggle,

		/// <summary>A number on a slider.</summary>
		[Icon( "linear_scale" )] Number,

		/// <summary>One of a list of <see cref="Options"/>.</summary>
		[Icon( "list" )] Choice,

		/// <summary>Typed in.</summary>
		[Icon( "text_fields" )] Text
	}

	/// <summary>
	/// One of a <see cref="Kind.Choice"/> setting's choices.
	/// </summary>
	[Expose]
	public class Option
	{
		/// <summary>
		/// What the convar is set to.
		/// </summary>
		[KeyProperty]
		public string Value { get; set; }

		/// <summary>
		/// What it's called in the menu. The value if empty.
		/// </summary>
		[KeyProperty]
		public string Title { get; set; }

		/// <summary>
		/// A material icon shown with it.
		/// </summary>
		[IconName]
		public string Icon { get; set; }
	}

	/// <summary>
	/// The convar it sets.
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// What it's called in the menu.
	/// </summary>
	public string Title { get; set; }

	/// <summary>
	/// The tab it's on. Empty or "General" puts it with the map and server settings.
	/// </summary>
	public string Group { get; set; }

	/// <summary>
	/// How it's picked.
	/// </summary>
	public Kind Type { get; set; }

	/// <summary>
	/// What it starts as, as the convar's text: 1 or 0 for a toggle, a number, a choice's value, or text.
	/// </summary>
	public string Default { get; set; }

	/// <summary>
	/// A number's lowest value.
	/// </summary>
	public float Min { get; set; }

	/// <summary>
	/// A number's highest value.
	/// </summary>
	public float Max { get; set; } = 100;

	/// <summary>
	/// What a number moves in.
	/// </summary>
	public float Step { get; set; } = 1;

	/// <summary>
	/// A choice's options, in order.
	/// </summary>
	public List<Option> Options { get; set; } = new();

	/// <summary>
	/// True if <paramref name="group"/> goes with the map and server settings: empty, or "General".
	/// </summary>
	public static bool IsGeneralGroup( string group ) => string.IsNullOrWhiteSpace( group ) || string.Equals( group, "General", StringComparison.OrdinalIgnoreCase );
}
