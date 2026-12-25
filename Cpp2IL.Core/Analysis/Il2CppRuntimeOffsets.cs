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

    // The Il2CppClass offsets below are from il2cpp-class-internals.h. After v29 the struct changed three times:
    //   v104 (6000.5.0a3) moved events, properties and nestedTypes behind rgctx_data.
    //   v108 (6000.6.0b1) merged implementedInterfaces and interfaceOffsets into one pointer.
    //   Unity 7000.0.0a11 added typeObject after unity_user_data, without a new metadata version.
    // In 32-bit builds the initialized flag and the vtable kept their offsets, because cctor_thread before them is aligned to 8 bytes.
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
        return is32 ? 0xBD : HasMergedInterfacesWithoutTypeObject(app) ? 0x12D : 0x135;
    }

    public static long ClassVTable(ApplicationAnalysisContext app)
    {
        var is32 = app.Binary.is32Bit;
        return is32 ? 0xC0 : HasMergedInterfacesWithoutTypeObject(app) ? 0x130 : 0x138;
    }

    private static bool HasMergedInterfacesWithoutTypeObject(ApplicationAnalysisContext app) =>
        app.MetadataVersion >= 108 && app.UnityVersion.LessThan(7000, 0, 0, UnityVersionType.Alpha, 11);

    public static long DelegateInvokeImpl(ApplicationAnalysisContext app) =>
        3L * app.Binary.PointerSizeBytes;
}
