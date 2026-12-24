using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Folds operations whose operands have become constant, and applies algebraic identities.
public static class ConstantFolder
{
    public static bool Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static bool Run(ISILControlFlowGraph cfg)
    {
        var changed = false;

        foreach (var block in cfg.Blocks)
        foreach (var instruction in block.Instructions)
            changed |= TryFold(instruction);

        return changed;
    }

    private static bool TryFold(Instruction instruction)
    {
        if (instruction is { OpCode: OpCode.Not, Operands: [_, Immediate n] })
            return ToConstant(instruction, n.Value == 0 ? 1 : 0);
        if (instruction is { OpCode: OpCode.BitwiseNot, Operands: [_, Immediate bn] })
            return ToConstant(instruction, ~bn.Value);
        if (instruction is { OpCode: OpCode.Negate, Operands: [_, Immediate m] })
            return ToConstant(instruction, -m.Value);

        // metadata handles are by definition never null
        if (instruction is { OpCode: OpCode.CheckEqual or OpCode.CheckNotEqual }
            && ((instruction.Operands[1] is TypeAnalysisContext && Constant(instruction.Operands[2]) == 0)
                || (instruction.Operands[2] is TypeAnalysisContext && Constant(instruction.Operands[1]) == 0)))
            return ToConstant(instruction, instruction.OpCode == OpCode.CheckEqual ? 0 : 1);

        // Binary constant folds.
        if (BinaryConstants(instruction, out var a, out var b))
        {
            switch (instruction.OpCode)
            {
                case OpCode.CheckEqual: return ToConstant(instruction, a == b ? 1 : 0);
                case OpCode.CheckNotEqual: return ToConstant(instruction, a != b ? 1 : 0);
                case OpCode.CheckLess: return ToConstant(instruction, a < b ? 1 : 0);
                case OpCode.CheckGreater: return ToConstant(instruction, a > b ? 1 : 0);
                case OpCode.CheckLessOrEqual: return ToConstant(instruction, a <= b ? 1 : 0);
                case OpCode.CheckGreaterOrEqual: return ToConstant(instruction, a >= b ? 1 : 0);
                case OpCode.Add: return ToConstant(instruction, unchecked(a + b));
                case OpCode.Subtract: return ToConstant(instruction, unchecked(a - b));
                case OpCode.Multiply: return ToConstant(instruction, unchecked(a * b));
                case OpCode.Divide when b != 0 && !(a == long.MinValue && b == -1): return ToConstant(instruction, a / b);
                case OpCode.Modulo when b != 0 && !(a == long.MinValue && b == -1): return ToConstant(instruction, a % b);
                case OpCode.And: return ToConstant(instruction, a & b);
                case OpCode.Or: return ToConstant(instruction, a | b);
                case OpCode.Xor: return ToConstant(instruction, a ^ b);
                case OpCode.ShiftLeft: return ToConstant(instruction, a << (int)(b & 0x3F));
                case OpCode.ShiftRight: return ToConstant(instruction, a >> (int)(b & 0x3F));
            }
        }

        // Same-local algebraic identities.
        if (instruction.Operands is [_, LocalVariable leftLocal, LocalVariable rightLocal] && ReferenceEquals(leftLocal, rightLocal))
        {
            switch (instruction.OpCode)
            {
                case OpCode.Xor:
                case OpCode.Subtract:
                    return ToConstant(instruction, 0);
                case OpCode.And:
                case OpCode.Or:
                    return ToMove(instruction, leftLocal);
            }
        }

        // One-constant algebraic identities.
        switch (instruction.OpCode)
        {
            case OpCode.And:
                if (Constant(instruction.Operands[1]) == 0 || Constant(instruction.Operands[2]) == 0)
                    return ToConstant(instruction, 0);
                return BooleanIdentity(instruction, 1) is { } andBool && ToMove(instruction, andBool);
            case OpCode.Or:
            case OpCode.Xor:
            case OpCode.Add:
                return Identity(instruction, 0);
            case OpCode.Multiply:
                if (Constant(instruction.Operands[1]) == 0 || Constant(instruction.Operands[2]) == 0)
                    return ToConstant(instruction, 0);
                return Identity(instruction, 1);
            case OpCode.Subtract:
            case OpCode.ShiftLeft:
            case OpCode.ShiftRight:
                return Constant(instruction.Operands[2]) == 0 && ToMove(instruction, instruction.Operands[1]);
        }

        return false;
    }

    // For a commutative op, if one operand is the identity constant, the result is the other operand.
    private static bool Identity(Instruction instruction, long identity)
    {
        if (Constant(instruction.Operands[1]) == identity)
            return ToMove(instruction, instruction.Operands[2]);
        if (Constant(instruction.Operands[2]) == identity)
            return ToMove(instruction, instruction.Operands[1]);
        return false;
    }

    // The boolean operand of `bool & const`, or null if that isn't the shape.
    private static IOperand? BooleanIdentity(Instruction instruction, long constant)
    {
        if (Constant(instruction.Operands[2]) == constant && IsBoolean(instruction.Operands[1]))
            return instruction.Operands[1];
        if (Constant(instruction.Operands[1]) == constant && IsBoolean(instruction.Operands[2]))
            return instruction.Operands[2];
        return null;
    }

    private static bool IsBoolean(IOperand operand) => operand is LocalVariable { Type.FullName: "System.Boolean" };

    private static bool BinaryConstants(Instruction instruction, out long left, out long right)
    {
        (left, right) = (0, 0);

        if (instruction.Operands is [_, Immediate a, Immediate b])
        {
            (left, right) = (a.Value, b.Value);
            return true;
        }

        return false;
    }

    private static long? Constant(IOperand operand) => operand is Immediate immediate ? immediate.Value : null;

    private static bool ToConstant(Instruction instruction, long value)
    {
        instruction.OpCode = OpCode.Move;
        instruction.SetOperands(instruction.Operands[0], new Immediate(value));
        return true;
    }

    private static bool ToMove(Instruction instruction, IOperand source)
    {
        instruction.OpCode = OpCode.Move;
        instruction.SetOperands(instruction.Operands[0], source);
        return true;
    }
}
