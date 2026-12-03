/// <summary>
/// The role a pip represents. Each role has a shared color in the overlay.
/// </summary>
public enum PipCategory
{
	/// <summary>
	/// White for ordinary props and uncategorized objects.
	/// </summary>
	Prop,

	/// <summary>
	/// Green for parts that move a contraption, such as wheels and thrusters.
	/// </summary>
	Motion,

	/// <summary>
	/// Amber for player-operated controls, such as buttons.
	/// </summary>
	Control,

	/// <summary>
	/// Blue for devices such as cameras, screens, and lights.
	/// </summary>
	Device
}

/// <summary>
/// Gives an object's pip the icon and category of this component.
/// On an object with several marked components, the first enabled one supplies the appearance.
/// </summary>
[AttributeUsage( AttributeTargets.Class, Inherited = true )]
public sealed class Pip : Attribute
{
	/// <summary>
	/// The role that determines the pip's color.
	/// </summary>
	public PipCategory Category { get; }

	/// <summary>
	/// Uses the component's <see cref="IconAttribute"/> and the color for this category.
	/// </summary>
	public Pip( PipCategory category = PipCategory.Prop )
	{
		Category = category;
	}

	/// <summary>
	/// Shows a public bool property as a toggle on the selected pip.
	/// The property is serialized and its title labels the switch.
	/// </summary>
	[AttributeUsage( AttributeTargets.Property )]
	public sealed class ToggleAttribute : PropertyAttribute
	{
		internal static bool Supports( PropertyDescription property )
		{
			return property is { IsStatic: false, IsIndexer: false, IsGetMethodPublic: true, IsSetMethodPublic: true }
				&& property.PropertyType == typeof( bool ) && property.HasAttribute<ToggleAttribute>();
		}
	}
}
