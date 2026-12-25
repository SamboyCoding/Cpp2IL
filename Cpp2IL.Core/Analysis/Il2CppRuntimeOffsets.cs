using AssetRipper.Primitives;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

internal static class Il2CppRuntimeOffsets
{
    public static long MethodInfoKlass(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return app.MetadataVersion < 29 ? (is32 ? 0x0C : 0x18) : (is32 ? 0x10 : 0x20);
    }

    public static long MethodInfoRgctx(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return app.MetadataVersion < 29 ? (is32 ? 0x18 : 0x30) : (is32 ? 0x1C : 0x38);
    }

    // Il2CppClass changed three times after v29, by il2cpp-class-internals.h of the first Unity release with each change:
    //   v104 (6000.5.0a3) moves events, properties and nestedTypes behind static_fields and rgctx_data, which come three pointers earlier
    //   v108 (6000.6.0b1) merges implementedInterfaces and interfaceOffsets into one pointer, so everything behind them comes one pointer earlier
    //   Unity 7000.0.0a11 adds typeObject behind unity_user_data, so everything behind it goes one pointer back. This is not tied to a metadata version: 7000.0.0a10 and a11 both write v111
    // In 32-bit builds the fields behind cctor_thread never moved, because that field is aligned to 8 bytes and the padding took up each change.
    public static long ClassStaticFields(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        if (app.MetadataVersion >= 108)
            return is32 ? 0x4C : 0x98;
        if (app.MetadataVersion >= 104)
            return is32 ? 0x50 : 0xA0;
        return is32 ? 0x5C : 0xB8;
    }

    public static long ClassRgctx(ApplicationAnalysisContext app) =>
        ClassStaticFields(app) + app.Binary.PointerSizeBytes;

    public static long ClassInitializedFlag(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        if (app.MetadataVersion < 29)
            return is32 ? 0xBA : 0x132;
        return is32 ? 0xBD : HasShortClassTail(app) ? 0x12D : 0x135;
    }

    public static long ClassVTable(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return is32 ? 0xC0 : HasShortClassTail(app) ? 0x130 : 0x138;
    }

    // 64-bit only: from v108 until Unity 7000.0.0a11 the fields behind cctor_thread sit one pointer earlier
    private static bool HasShortClassTail(ApplicationAnalysisContext app) =>
        app.MetadataVersion >= 108 && app.UnityVersion.LessThan(7000, 0, 0, UnityVersionType.Alpha, 11);

    public static long DelegateInvokeImpl(ApplicationAnalysisContext app) =>
        3L * app.Binary.PointerSizeBytes;
}
