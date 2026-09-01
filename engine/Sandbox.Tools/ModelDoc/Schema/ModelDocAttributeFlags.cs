namespace Sandbox.ModelDoc.Schema;

/// <summary>Native `ModelDocAttributeFlags_t` (src/public/modeldoc_lib/modeldoc_constants.h).</summary>
[System.Flags]
public enum ModelDocAttributeFlags
{
	None = 0,
	NoUi = 1,
	NoCopy = 2,
	NoAutoSerialize = 4,
	OmitDefault = 8,
}
