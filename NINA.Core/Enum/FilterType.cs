using System.ComponentModel;

namespace NINA.Core.Enum {
    [TypeConverter(typeof(NINA.Core.Utility.EnumDescriptionTypeConverter))]
    public enum FilterType {
        [Description("LblLuminance")]
        Luminance,

        [Description("LblBroadband")]
        Broadband,

        [Description("LblNarrowband")]
        Narrowband,

        [Description("LblOpaque")]
        Opaque
    }
}
