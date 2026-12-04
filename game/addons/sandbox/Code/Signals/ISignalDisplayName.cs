/// <summary>
/// A component with wireable ports can give itself a more specific name than its type's title, so several of the same
/// thing on one contraption can be told apart when wiring them.
/// Return null to use the type's title.
/// </summary>
public interface ISignalDisplayName
{
	/// <summary>
	/// The name shown for this component when wiring it.
	/// </summary>
	string SignalDisplayName { get; }
}
