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

    public static long ClassStaticFields(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return app.MetadataVersion >= 112 ? (is32 ? 0x4C : 0x98) : (is32 ? 0x5C : 0xB8);
    }

    public static long ClassRgctx(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return app.MetadataVersion >= 112 ? (is32 ? 0x50 : 0xA0) : (is32 ? 0x60 : 0xC0);
    }

    public static long ClassInitializedFlag(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        if (app.MetadataVersion >= 112)
            return is32 ? 0xB5 : 0x12D;
        if (app.MetadataVersion < 29)
            return is32 ? 0xBA : 0x132;
        return is32 ? 0xBD : 0x135;
    }

    public static long ClassVTable(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return app.MetadataVersion >= 112 ? (is32 ? 0xB8 : 0x130) : (is32 ? 0xC0 : 0x138);
    }

    public static long DelegateInvokeImpl(ApplicationAnalysisContext app) =>
        3L * app.Binary.PointerSizeBytes;
}
