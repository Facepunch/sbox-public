namespace Sandbox;

[AttributeUsage( AttributeTargets.Method )]
public class ConCmdAttribute : ConVarAttribute
{
	public struct AutoCompleteResult
	{
		public string Command { get; set; }
		public string Description { get; set; }
		public string Location { get; set; }
	};

	public ConCmdAttribute( string name = null, ConVarFlags flags = default ) : base( name, flags )
	{

	}

	/// <summary>
	/// Suggests values for a command's first argument.
	/// </summary>
	internal interface IAutoCompleteProvider
	{
		/// <summary>
		/// Values for what's been typed of the argument, each result's <see cref="AutoCompleteResult.Command"/> a value.
		/// It does its own filtering, so it can match anywhere in a value.
		/// </summary>
		static abstract IEnumerable<AutoCompleteResult> GetAutoComplete( string partial );
	}

	/// <summary>
	/// Suggests values for this command's first argument, see <see cref="AutoCompleteProviderAttribute{T}"/>.
	/// </summary>
	[AttributeUsage( AttributeTargets.Method )]
	internal abstract class AutoCompleteProviderAttribute : Attribute
	{
		internal abstract IEnumerable<AutoCompleteResult> GetAutoComplete( string partial );
	}

	/// <summary>
	/// Suggests values for this command's first argument from <typeparamref name="T"/>.
	/// </summary>
	internal sealed class AutoCompleteProviderAttribute<T> : AutoCompleteProviderAttribute where T : IAutoCompleteProvider
	{
		internal override IEnumerable<AutoCompleteResult> GetAutoComplete( string partial ) => T.GetAutoComplete( partial );
	}
}
