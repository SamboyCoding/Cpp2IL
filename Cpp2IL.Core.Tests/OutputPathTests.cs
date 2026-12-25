using System.IO;
using System.Linq;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Tests;

public class OutputPathTests
{
    [TestCase("A\nB", "A_000AB")]
    [TestCase("A\tB", "A_0009B")]
    [TestCase("\0\u0001\u001F", "_0000_0001_001F", TestName = "CleanPathElement_EncodesNullAndC0Controls")]
    [TestCase("\u0002", "_0002", TestName = "CleanPathElement_EncodesSingleControlChar")]
    [TestCase("\u0002\u0016", "_0002_0016", TestName = "CleanPathElement_EncodesMultipleControlChars")]
    [TestCase("\u007F\u0085", "_007F_0085", TestName = "CleanPathElement_EncodesC1Controls")]
    [TestCase("Type<T>", "Type_T_")]
    [TestCase("CON", "__invalidwin32name_CON__")]
    [TestCase("con", "__invalidwin32name_con__")]
    [TestCase("CON.txt", "__invalidwin32name_CON.txt__")]
    [TestCase("CON .txt", "__invalidwin32name_CON .txt__")]
    [TestCase("Console", "Console")]
    [TestCase("Foo.", "Foo_002E")]
    [TestCase("Foo ", "Foo_0020")]
    [TestCase(".", "_002E")]
    [TestCase("..", "_002E_002E")]
    [TestCase("\u0002.", "_0002_002E", TestName = "CleanPathElement_EncodesControlAndTrailingDot")]
    [TestCase("Ordinary.Type", "Ordinary.Type")]
    [TestCase("", "")]
    public void CleanPathElementSanitizesInvalidAndControlCharacters(string name, string expected)
    {
        Assert.That(MiscUtils.CleanPathElement(name), Is.EqualTo(expected));
    }

    [Test]
    public void NamespaceAsSubdirsCleansEachSegmentIndividually()
    {
        Cpp2IlApi.ResetInternalState();
        try
        {
            var context = TestGameLoader.LoadSimple2019Game();
            var type = context.SystemTypes.SystemObjectType;

            type.Namespace = "PubScale.Sdk?One\r.CON";
            Assert.That(
                type.NamespaceAsSubdirs,
                Is.EqualTo(Path.Combine("PubScale", "Sdk_One_000D", "__invalidwin32name_CON__")));

            type.Namespace = string.Empty;
            Assert.That(type.NamespaceAsSubdirs, Is.EqualTo(string.Empty));
        }
        finally
        {
            Cpp2IlApi.ResetInternalState();
        }
    }

    [Test]
    public void ExportersEscapeControlCharactersAndReservedNamesInPaths()
    {
        var root = Directory.CreateTempSubdirectory("cpp2il_paths_");
        try
        {
            Cpp2IlApi.ResetInternalState();
            var context = TestGameLoader.LoadSimple2019Game();
            var assembly = context.SystemTypes.SystemObjectType.DeclaringAssembly;

            var nestedType = assembly.Types.First(t => t.DeclaringType is { DeclaringType: null } && t.Methods.Count > 0);
            var declaringType = nestedType.DeclaringType!;

            var topLevelTypes = assembly.TopLevelTypes
                .Where(t => t != declaringType && t.Methods.Count > 0)
                .Take(4)
                .ToList();
            Assert.That(topLevelTypes, Has.Count.EqualTo(4));

            var namespacedType = topLevelTypes[0];
            var controlTypeA = topLevelTypes[1];
            var controlTypeB = topLevelTypes[2];
            var reservedNameType = topLevelTypes[3];

            namespacedType.Namespace = "PubScale.Sdk?One\r.CON";
            namespacedType.Name = "Example\nType";

            controlTypeA.Namespace = string.Empty;
            controlTypeA.Name = "\u0002";

            controlTypeB.Namespace = string.Empty;
            controlTypeB.Name = "\u0008";

            reservedNameType.Namespace = string.Empty;
            reservedNameType.Name = "con";

            declaringType.Namespace = "PubScale.SdkOne";
            declaringType.Name = "NativeAdDisplayHandler";
            nestedType.Name = "\u0008";

            context.Assemblies.Clear();
            context.Assemblies.Add(assembly);
            assembly.Types.Clear();
            assembly.Types.AddRange([namespacedType, controlTypeA, controlTypeB, reservedNameType, nestedType]);

            new IsilDumpOutputFormat().DoOutput(context, root.FullName);
            new DiffableCsOutputFormat().DoOutput(context, root.FullName);

            var cleanAsm = assembly.CleanAssemblyName;
            var namespacedRel = Path.Combine(cleanAsm, "PubScale", "Sdk_One_000D", "__invalidwin32name_CON__", "Example_000AType");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(File.Exists(Path.Combine(root.FullName, "IsilDump", namespacedRel + ".txt")), Is.True);
                Assert.That(File.Exists(Path.Combine(root.FullName, "DiffableCs", namespacedRel + ".cs")), Is.True);

                Assert.That(File.Exists(Path.Combine(root.FullName, "IsilDump", cleanAsm, "_0002.txt")), Is.True);
                Assert.That(File.Exists(Path.Combine(root.FullName, "IsilDump", cleanAsm, "_0008.txt")), Is.True);
                Assert.That(File.Exists(Path.Combine(root.FullName, "DiffableCs", cleanAsm, "_0002.cs")), Is.True);
                Assert.That(File.Exists(Path.Combine(root.FullName, "DiffableCs", cleanAsm, "_0008.cs")), Is.True);

                Assert.That(File.Exists(Path.Combine(root.FullName, "IsilDump", cleanAsm, "__invalidwin32name_con__.txt")), Is.True);
                Assert.That(File.Exists(Path.Combine(root.FullName, "DiffableCs", cleanAsm, "__invalidwin32name_con__.cs")), Is.True);

                Assert.That(
                    File.Exists(Path.Combine(root.FullName, "IsilDump", cleanAsm, "PubScale", "SdkOne", "NativeAdDisplayHandler_NestedType__0008.txt")),
                    Is.True);
            }
        }
        finally
        {
            Cpp2IlApi.ResetInternalState();
            root.Delete(true);
        }
    }
}
