namespace Sandbox.ModelDoc.Schema;

/// <summary>What's special about an attribute.</summary>
[System.Flags]
public enum ModelDocAttributeFlags
{
	None = 0,
	NoUi = 1,
	NoCopy = 2,
	NoAutoSerialize = 4,
	OmitDefault = 8,
}
