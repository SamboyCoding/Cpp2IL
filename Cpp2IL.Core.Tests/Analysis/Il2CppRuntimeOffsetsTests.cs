using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

// StringComparer.get_Ordinal checks the class's initialized flag, loads its static_fields pointer and returns s_ordinal.
// Both Il2CppClass offsets moved in v104 and again in v108, so the getter only comes out as a field read with the right layout.
public class Il2CppRuntimeOffsetsTests
{
    [SetUp]
    public void Setup() => Cpp2IlApi.ResetInternalState();

    [Test]
    public void StaticFieldReadIsRecoveredOnV106() => AssertOrdinalGetterReturnsItsStaticField(TestGameLoader.LoadSimpleV106Game());

    [Test]
    public void StaticFieldReadIsRecoveredOnV108() => AssertOrdinalGetterReturnsItsStaticField(TestGameLoader.LoadSimpleV108Game());

    private static void AssertOrdinalGetterReturnsItsStaticField(ApplicationAnalysisContext appContext)
    {
        var getter = appContext.AllTypes.Single(t => t.FullName == "System.StringComparer").Methods.Single(m => m.Name == "get_Ordinal");
        getter.Analyze();

        var returned = getter.ControlFlowGraph!.Blocks.SelectMany(b => b.Instructions).Single(i => i.OpCode == OpCode.Return).Operands.Single();
        Assert.That(returned, Is.TypeOf<FieldReference>());
        var field = ((FieldReference)returned).Field;
        Assert.That(field.IsStatic, Is.True);
        Assert.That(field.Name, Is.EqualTo("s_ordinal"));
    }
}
