namespace Reef.Core.LoweredExpressions;

public interface IStatement;

public interface IOperand
{
    /// <summary>
    /// The type of the value produced by this operand
    /// </summary>
    ILoweredTypeReference ValueType { get; }
};

public interface IRValue
{
    ILoweredTypeReference ValueType { get; }
}

public interface ITerminator;

public record BasicBlockId(string Id)
{
    public string Id { get; set; } = Id;
}

public record BasicBlock(BasicBlockId Id, IReadOnlyList<IStatement> Statements, ITerminator? Terminator = null)
{
    public ITerminator? Terminator { get; set; } = Terminator;
}

public record SwitchInt(
    IOperand Operand,
    Dictionary<int, BasicBlockId> Cases,
    BasicBlockId Otherwise) : ITerminator;

public record FillArray(IOperand Value, ulong Count) : IRValue
{
    public ILoweredTypeReference ValueType => new LoweredArray(Value.ValueType, Count);
}

public interface IFunctionReference;

public record MethodCall(IFunctionReference Function, IReadOnlyList<IOperand> Arguments, IPlace PlaceDestination, BasicBlockId GoToAfter) : ITerminator;

public record Assert(IOperand Value, BasicBlockId GoTo) : ITerminator;

public record Return : ITerminator;

public record GoTo(BasicBlockId BasicBlockId) : ITerminator;

public record LocalAlive(string Local) : IStatement;
public record LocalDead(string Local) : IStatement;

public record Assign(IPlace Place, IRValue RValue) : IStatement;

public interface IPlace
{
    /// <summary>
    /// The type of the value stored in this place
    /// </summary>
    ILoweredTypeReference ValueType { get; }
}

public record Local(string LocalName, ILoweredTypeReference ValueType) : IPlace;

public record Index(IPlace ArrayPlace, IOperand ArrayIndex) : IPlace
{
    public ILoweredTypeReference ValueType => ArrayPlace.ValueType switch
    {
        LoweredArray array => array.ElementType,
        _ => throw new InvalidOperationException("Expected array type"),
    };
}

public record Deref(IPlace PointerPlace) : IPlace
{
    public ILoweredTypeReference ValueType => PointerPlace.ValueType switch
    {
        LoweredPointer ptr => ptr.PointerTo,
        LoweredEphemeralPointer ePtr => ePtr.PointerTo,
        _ => throw new InvalidOperationException("Expected Pointer"),
    };
}

public record Field(IPlace FieldOwner, string FieldName, string VariantName, ILoweredTypeReference ValueType) : IPlace;

public record StaticField(LoweredConcreteTypeReference Type, string FieldName, ILoweredTypeReference ValueType) : IPlace;

public record BinaryOperation(IOperand LeftOperand, IOperand RightOperand, BinaryOperationKind Kind, ILoweredTypeReference ValueType) : IRValue;

public record UnaryOperation(IOperand Operand, UnaryOperationKind Kind, ILoweredTypeReference ValueType) : IRValue;

public record Use(IOperand Operand) : IRValue
{
    public ILoweredTypeReference ValueType => Operand.ValueType;
}

public record CreateObject(LoweredConcreteTypeReference Type) : IRValue
{
    public ILoweredTypeReference ValueType => Type;
}

public record CreateArray(LoweredArray Array) : IRValue
{
    public ILoweredTypeReference ValueType => Array;
}

public record Copy(IPlace Place) : IOperand
{
    public ILoweredTypeReference ValueType => Place.ValueType;
}

public record AddressOf(IPlace Place) : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.UInt64, []);
}

public record StringConstant(string Value) : IOperand {
    public ILoweredTypeReference ValueType { get; } = new LoweredPointer(
        new LoweredConcreteTypeReference(
            DefId.BoxedValue,
            [new LoweredConcreteTypeReference(DefId.String, [])]
        )
    );
}

public record CharConstant(char Value) : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.Char, []);
}

public record IntConstant(long Value, byte ByteSize) : IOperand
{
    public ILoweredTypeReference ValueType => new LoweredConcreteTypeReference(
        ByteSize switch
        {
            1 => DefId.Int8,
            2 => DefId.Int16,
            4 => DefId.Int32,
            8 => DefId.Int64,
            _ => throw new InvalidOperationException("Invalid byte size"),
        },
        []
    );
}

public record UIntConstant(ulong Value, byte ByteSize) : IOperand
{
    public ILoweredTypeReference ValueType => new LoweredConcreteTypeReference(
        ByteSize switch
        {
            1 => DefId.UInt8,
            2 => DefId.UInt16,
            4 => DefId.UInt32,
            8 => DefId.UInt64,
            _ => throw new InvalidOperationException("Invalid byte size"),
        },
        []
    );
}

public record SizeOf(ILoweredTypeReference Type) : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.UInt64, []);
}

public record TypeIdOf(ILoweredTypeReference Type) : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.TypeId, []);
}

public record BoolConstant(bool Value) : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.Boolean, []);
}

public record FunctionPointerConstant(LoweredFunctionReference Value) : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.MethodPointer, []);
}

public record UnitConstant : IOperand
{
    public ILoweredTypeReference ValueType { get; } = new LoweredConcreteTypeReference(DefId.Unit, []);
}

public enum BinaryOperationKind
{
    Add,
    Subtract,
    Multiply,
    Divide,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
    Equal,
    NotEqual,
    Modulo,
}

public enum UnaryOperationKind
{
    Not,
    Negate
}

public interface IMethod
{
    DefId Id { get; }
    string Name { get; }
    IReadOnlyList<LoweredGenericPlaceholder> TypeParameters { get; }
    MethodLocal ReturnValue { get; }
    List<MethodLocal> ParameterLocals { get; }
}

public enum InstanceBoxed
{
    NotInstance,
    Boxed,
    Unboxed
}

public record LoweredMethod(
    DefId Id,
    string Name,
    IReadOnlyList<LoweredGenericPlaceholder> TypeParameters,
    IReadOnlyList<BasicBlock> BasicBlocks,
    MethodLocal ReturnValue,
    List<MethodLocal> ParameterLocals,
    List<MethodLocal> Locals,
    InstanceBoxed InstanceBoxed,
    BasicBlockId? UnwindContinueToBlock = null,
    DefId? LocalsTypeId = null,
    DefId? ClosureTypeId = null) : IMethod;

public record LoweredExternMethod(
    DefId Id,
    string Name,
    IReadOnlyList<LoweredGenericPlaceholder> TypeParameters,
    MethodLocal ReturnValue,
    List<MethodLocal> ParameterLocals) : IMethod;

public record MethodLocal(string CompilerGivenName, string? UserGivenName, ILoweredTypeReference Type);

public record MethodPointerFunctionReference(IOperand MethodPointer) : IFunctionReference;

public record LoweredFunctionReference(
    DefId DefinitionId,
    IReadOnlyList<ILoweredTypeReference> TypeArguments) : ILoweredTypeReference, IFunctionReference
{
    public override string? ToString() => FullyQualifiedName;

    public string FullyQualifiedName => $"{DefinitionId.FullName}{(TypeArguments.Count == 0 ? "" : $"::<{string.Join(", ", TypeArguments.Select(x => x.FullyQualifiedName))}>")}";
}

public interface ILoweredTypeReference
{
    string FullyQualifiedName { get; }
}

public record LoweredConcreteTypeReference(
    DefId DefinitionId,
    IReadOnlyList<ILoweredTypeReference> TypeArguments) : ILoweredTypeReference
{
    public override string? ToString() => FullyQualifiedName;

    public string FullyQualifiedName => $"{DefinitionId.FullName}{(TypeArguments.Count == 0 ? "" : $"::<{string.Join(", ", TypeArguments.Select(x => x.FullyQualifiedName))}>")}";
}

public record LoweredGenericPlaceholder(DefId OwnerDefinitionId, string PlaceholderName) : ILoweredTypeReference
{
    public override string? ToString() => FullyQualifiedName;

    public string FullyQualifiedName => $"{OwnerDefinitionId.FullName}:::{PlaceholderName}";
}

public record LoweredArray(ILoweredTypeReference ElementType, ulong? Length) : ILoweredTypeReference
{
    public override string? ToString()
    {
        return FullyQualifiedName;
    }

    public string FullyQualifiedName => $"[{ElementType.FullyQualifiedName}; {Length?.ToString() ?? "dynamic"}]";
}

// A pointer type that can only be stored on the stack
public record LoweredEphemeralPointer(LoweredConcreteTypeReference PointerTo) : ILoweredTypeReference
{
    public override string? ToString()
    {
        return FullyQualifiedName;
    }

    public string FullyQualifiedName => $"^{PointerTo.FullyQualifiedName}";
}

public record LoweredPointer(ILoweredTypeReference PointerTo) : ILoweredTypeReference
{
    public override string? ToString()
    {
        return FullyQualifiedName;
    }

    public string FullyQualifiedName => $"*{PointerTo.FullyQualifiedName}";
}
public record RawPointer : ILoweredTypeReference
{
    public override string? ToString() => FullyQualifiedName;

    public string FullyQualifiedName => "rawPointer";
}

public record DataType(
    DefId Id,
    string Name,
    IReadOnlyList<LoweredGenericPlaceholder> TypeParameters,
    IReadOnlyList<DataTypeVariant> Variants,
    IReadOnlyList<StaticDataTypeField> StaticFields);


public record DataTypeVariant(string Name, IReadOnlyList<DataTypeField> Fields);

public record DataTypeField(string Name, ILoweredTypeReference Type);

public record StaticDataTypeField(
    string Name,
    ILoweredTypeReference Type,
    IReadOnlyList<BasicBlock> InitializerBasicBlocks,
    IReadOnlyList<MethodLocal> InitializerLocals,
    MethodLocal ReturnValueLocal);


public class LoweredProgram
{
    public required IReadOnlyList<DataType> DataTypes { get; init; }
    public required IReadOnlyList<IMethod> Methods { get; init; }
}
