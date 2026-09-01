using System.Collections.Generic;

namespace Sandbox.ModelDoc.Schema;

public sealed class ModelDocAttributeSchema
{
	public string SerializedName { get; }
	public string DataType { get; }
	public ModelDocAttributeKind Kind { get; }
	public string DisplayName { get; }
	public string HelpText { get; }
	public string SubTypeToken { get; }
	public IReadOnlyList<string> Choices { get; }
	public ModelDocAttributeFlags Flags { get; }
	public double? Minimum { get; }
	public double? Maximum { get; }

	// The native default initializer, or "" when the member has none.
	public string DefaultExpression { get; }

	public ModelDocAttributeSchema(
		string serializedName,
		string dataType,
		ModelDocAttributeKind kind = ModelDocAttributeKind.Value,
		string displayName = "",
		string helpText = "",
		string subTypeToken = "",
		IReadOnlyList<string> choices = null,
		ModelDocAttributeFlags flags = ModelDocAttributeFlags.None,
		double? minimum = null,
		double? maximum = null,
		string defaultExpression = "" )
	{
		SerializedName = serializedName;
		DataType = dataType;
		Kind = kind;
		DisplayName = displayName;
		HelpText = helpText;
		SubTypeToken = subTypeToken;
		Choices = choices ?? [];
		Flags = flags;
		Minimum = minimum;
		Maximum = maximum;
		DefaultExpression = defaultExpression;
	}
}
