using System.Diagnostics;
using Reef.Core.Expressions;
using Reef.Core.LoweredExpressions;
using Index = Reef.Core.LoweredExpressions.Index;
using MethodCall = Reef.Core.LoweredExpressions.MethodCall;
using TypeChecker = Reef.Core.TypeChecking.TypeChecker;

namespace Reef.Core.Abseil;

public partial class ProgramAbseil
{
    private uint _controlFlowDepth;
    private readonly Stack<LoopBasicBlocks> _loopBasicBlocksStack = [];

    private record LoopBasicBlocks(BasicBlockId ContinueTo, BasicBlockId BreakTo);

    private interface IExpressionResult
    {
        IOperand ToOperand();
    }

    private sealed record OperandResult(IOperand Value) : IExpressionResult
    {
        public IOperand ToOperand() => Value;
    }

    private sealed record PlaceResult(IPlace Value) : IExpressionResult
    {
        public IOperand ToOperand() => new Copy(Value);
    }

    private IExpressionResult LowerExpression(ExpressionValue expression, IPlace? destination)
    {
        return LowerExpression(expression.Value, destination, expression.DestinationType is null ? null : GetTypeReference(expression.DestinationType));
    }

    private IExpressionResult LowerExpression(IExpression expression, IPlace? destination, ILoweredTypeReference? destinationType)
    {
        Debug.Assert(_basicBlocks[^1].Terminator is null);
        var result = expression switch
        {
            BinaryOperatorExpression binaryOperatorExpression => LowerBinaryExpression(
                binaryOperatorExpression, destination),
            BlockExpression blockExpression => LowerBlock(blockExpression, destination),
            GrabExpression grabExpression => LowerGrab(grabExpression, destination),
            WhileExpression whileExpression => LowerWhile(whileExpression, destination),
            ForExpression forExpression => LowerFor(forExpression, destination),
            BreakExpression => LowerBreak(),
            ContinueExpression => LowerContinue(),
            IfExpressionExpression ifExpressionExpression => LowerIf(ifExpressionExpression, destination),
            MatchesExpression matchesExpression => LowerMatches(matchesExpression, destination),
            MatchExpression matchExpression => LowerMatch(matchExpression, destination),
            MemberAccessExpression memberAccessExpression => LowerMemberAccess(memberAccessExpression,
                destination),
            MethodCallExpression methodCallExpression => LowerMethodCall(methodCallExpression, destination),
            MethodReturnExpression methodReturnExpression => LowerReturn(methodReturnExpression),
            ObjectInitializerExpression objectInitializerExpression => LowerObjectInitializer(
                objectInitializerExpression, destination),
            StaticMemberAccessExpression staticMemberAccessExpression => LowerStaticMemberAccess(
                staticMemberAccessExpression, destination),
            TupleExpression tupleExpression => LowerTuple(tupleExpression, destination),
            UnaryOperatorExpression unaryOperatorExpression => LowerUnaryOperator(unaryOperatorExpression,
                destination),
            UnionClassVariantInitializerExpression unionClassVariantInitializerExpression =>
                LowerUnionClassVariantInitializer(unionClassVariantInitializerExpression, destination),
            ValueAccessorExpression valueAccessorExpression => LowerValueAccessor(valueAccessorExpression,
                destination),
            VariableDeclarationExpression variableDeclarationExpression => LowerVariableDeclaration(
                variableDeclarationExpression),
            CollectionExpression collectionExpression => LowerCollectionExpression(collectionExpression, destination),
            FillCollectionExpression fillCollectionExpression => LowerFillCollectionExpression(fillCollectionExpression, destination),
            IndexExpression indexExpression => LowerIndexExpression(indexExpression, destination),
            _ => throw new ArgumentOutOfRangeException(nameof(expression))
        };

        if (destinationType is not null)
        {
            if (!EqualTypeReferences(destinationType, GetTypeReference(expression.ResolvedType.NotNull())))
            {
                throw new NotImplementedException();
            }
        }

        return result;
    }

    private IExpressionResult LowerIndexExpression(
        IndexExpression indexExpression, IPlace? destination)
    {
        var boundsCheckResultLocalName = LocalName((uint)_locals.Count);
        _locals.Add(new MethodLocal(boundsCheckResultLocalName, null, GetBuiltInTypeReference(DefId.Boolean)));

        var index = LowerExpression(indexExpression.Index.NotNull(), destination: null);

        var collectionType = GetTypeReference(indexExpression.Collection.ValueType.NotNull());
        var arrayType = collectionType switch
        {
            LoweredArray x => x,
            LoweredPointer(LoweredConcreteTypeReference x) => (x.TypeArguments[0] as LoweredArray).NotNull(),
            _ => throw new InvalidOperationException()
        };

        var collectionResult = LowerExpression(indexExpression.Collection, destination: null);
        IPlace collectionPlace;
        if (collectionResult is PlaceResult(var place))
        {
            collectionPlace = place;
        }
        else if (collectionResult is OperandResult(var operand))
        {
            var localName = LocalName((uint)_locals.Count);
            _locals.Add(new MethodLocal(localName, null, collectionType));
            collectionPlace = new Local(localName);
            _basicBlockStatements.Add(
                new Assign(collectionPlace, new Use(operand)));
        }
        else
        {
            throw new UnreachableException();
        }

        if (collectionType is LoweredPointer)
        {
            collectionPlace = new Field(new Deref(collectionPlace), "Value", ClassVariantName);
        }

        _basicBlockStatements.Add(
            new Assign(new Local(boundsCheckResultLocalName),
                new BinaryOperation(
                    index.ToOperand(),
                    arrayType.Length is not null
                        ? new UIntConstant(arrayType.Length.Value, 8)
                        : new Copy(new Field(collectionPlace, "length", ClassVariantName)),
                    BinaryOperationKind.LessThan)));

        var nextBasicBlockId = new BasicBlockId($"bb{_basicBlocks.Count}");

        _basicBlocks[^1].Terminator = new Assert(
            new Copy(new Local(boundsCheckResultLocalName)),
            nextBasicBlockId);

        _basicBlockStatements = [];
        _basicBlocks.Add(new BasicBlock(nextBasicBlockId, _basicBlockStatements));

        var indexPlace = new Index(collectionPlace, index.ToOperand());

        if (destination is not null)
        {
            _basicBlockStatements.Add(new Assign(
                destination,
                new Use(new Copy(indexPlace))));
        }
        else
        {
            destination = indexPlace;
        }

        return new PlaceResult(destination);
    }

    private IExpressionResult LowerFillCollectionExpression(
        FillCollectionExpression fillCollectionExpression, IPlace? destination)
    {
        var type = GetTypeReference(fillCollectionExpression.ResolvedType.NotNull());
        if (destination is null)
        {
            var localName = LocalName((uint)_locals.Count);
            var local = new MethodLocal(localName, null, type);
            _locals.Add(local);
            destination = new Local(localName);
        }

        var (arrayType, newDestination) = CreateArray(type, destination);

        var valueResult = LowerExpression(fillCollectionExpression.Element, destination: null);

        if (arrayType.Length is null)
        {
            throw new UnreachableException("Fill collection expression will always have a compile time constant");
        }

        _basicBlockStatements.Add(new Assign(
            new Field(newDestination, "length", ClassVariantName),
            new Use(new UIntConstant(arrayType.Length.Value, 8))
        ));

        _basicBlockStatements.Add(new Assign(
            newDestination,
            new FillArray(valueResult.ToOperand(), arrayType.Length.Value)));

        return new PlaceResult(destination);
    }

    private IExpressionResult LowerCollectionExpression(CollectionExpression collectionExpression, IPlace? destination)
    {
        var type = GetTypeReference(collectionExpression.ResolvedType.NotNull());
        if (destination is null)
        {
            var localName = LocalName((uint)_locals.Count);
            var local = new MethodLocal(localName, null, type);
            _locals.Add(local);
            destination = new Local(localName);
        }

        var (arrayType, newDestination) = CreateArray(type, destination);

        if (arrayType.Length is null)
        {
            throw new UnreachableException("Fill collection expression will always have a compile time constant");
        }

        _basicBlockStatements.Add(new Assign(
            new Field(newDestination, "length", ClassVariantName),
            new Use(new UIntConstant(arrayType.Length.Value, 8))
        ));

        Debug.Assert(arrayType.Length == (ulong)collectionExpression.Elements.Count);

        for (var i = 0u; i < collectionExpression.Elements.Count; i++)
        {
            LowerExpression(collectionExpression.Elements[(int)i], new Index(newDestination, new UIntConstant(i, 8)));
        }

        return new PlaceResult(destination);
    }

    private (LoweredArray, IPlace) CreateArray(ILoweredTypeReference type, IPlace destination)
    {
        if (type is LoweredPointer(LoweredConcreteTypeReference pointerTo))
        {
            _basicBlocks[^1].Terminator = new MethodCall(
                new LoweredFunctionReference(DefId.Allocate, []),
                [new SizeOf(pointerTo)],
                destination,
                new BasicBlockId($"bb{_basicBlocks.Count}"));

            _basicBlockStatements = [];
            _basicBlocks.Add(new BasicBlock(new BasicBlockId($"bb{_basicBlocks.Count}"), _basicBlockStatements));

            type = pointerTo.TypeArguments[0];

            _basicBlockStatements.AddRange([
                new Assign(
                    new Deref(destination),
                    new CreateObject(BoxedValueType(type))
                ),
                new Assign(
                    new Field(new Deref(destination), "ObjectHeader", ClassVariantName),
                    new CreateObject(new LoweredConcreteTypeReference(DefId.ObjectHeader, []))
                ),
                new Assign(
                    new Field(new Field(new Deref(destination), "ObjectHeader", ClassVariantName), "TypeId", ClassVariantName),
                    new Use(new TypeIdOf(type))
                )
            ]);

            destination = new Field(new Deref(destination), "Value", ClassVariantName);
        }

        if (type is not LoweredArray arrayType)
        {
            throw new InvalidOperationException($"Expected array type, but found {type}");
        }

        _basicBlockStatements.Add(new Assign(
            destination,
            new CreateArray(arrayType)));

        return (arrayType, destination);
    }

    private IExpressionResult LowerContinue()
    {
        var loopBasicBlocks = _loopBasicBlocksStack.Peek();
        _basicBlocks[^1].Terminator = new GoTo(loopBasicBlocks.ContinueTo);
        GetNextEmptyBasicBlock();

        return new OperandResult(new UnitConstant());
    }

    private IExpressionResult LowerBreak()
    {
        var loopBasicBlocks = _loopBasicBlocksStack.Peek();
        _basicBlocks[^1].Terminator = new GoTo(loopBasicBlocks.BreakTo);
        GetNextEmptyBasicBlock();

        return new OperandResult(new UnitConstant());
    }

    private IExpressionResult LowerFor(ForExpression expression, IPlace? destination)
    {
        if (expression.InitializerExpression is not null)
        {
            LowerExpression(expression.InitializerExpression, destination: null);
        }

        var beginningBasicBlockId = GetNextEmptyBasicBlock();
        var afterBasicBlockId = new BasicBlockId("after");
        var bodyBasicBlockId = new BasicBlockId("body");
        var bodyEndBasicBlockId = new BasicBlockId("body");

        _controlFlowDepth++;
        _loopBasicBlocksStack.Push(new LoopBasicBlocks(ContinueTo: bodyEndBasicBlockId, BreakTo: afterBasicBlockId));

        var checkValue = expression.CheckExpression is null
            ? new BoolConstant(true)
            : LowerExpression(expression.CheckExpression, null).ToOperand();

        _basicBlocks[^1].Terminator = new SwitchInt(
            checkValue,
            new Dictionary<int, BasicBlockId>
            {
                { 0, afterBasicBlockId }
            },
            bodyBasicBlockId);

        bodyBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
        var bodyResult = LowerExpression(expression.Body.NotNull(), null);

        bodyEndBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

        if (expression.IncrementExpression is not null)
        {
            LowerExpression(expression.IncrementExpression, null);
        }

        _basicBlocks[^1].Terminator = new GoTo(beginningBasicBlockId);

        afterBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

        _controlFlowDepth--;
        _loopBasicBlocksStack.Pop();

        if (destination is not null)
        {
            _basicBlockStatements.Add(new Assign(
                destination,
                new Use(bodyResult.ToOperand())));
        }

        return bodyResult;
    }

    private IExpressionResult LowerWhile(WhileExpression expression, IPlace? destination)
    {
        var beginningBasicBlockId = GetNextEmptyBasicBlock();
        var afterBasicBlockId = new BasicBlockId("after");
        var bodyBasicBlockId = new BasicBlockId("body");

        _controlFlowDepth++;
        _loopBasicBlocksStack.Push(new LoopBasicBlocks(beginningBasicBlockId, afterBasicBlockId));

        var checkValue = LowerExpression(expression.Check.NotNull(), null);

        _basicBlocks[^1].Terminator = new SwitchInt(
            checkValue.ToOperand(),
            new Dictionary<int, BasicBlockId>
            {
                { 0, afterBasicBlockId }
            },
            bodyBasicBlockId);

        bodyBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
        var bodyResult = LowerExpression(expression.Body.NotNull(), null);

        _basicBlocks[^1].Terminator = new GoTo(beginningBasicBlockId);

        afterBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

        _controlFlowDepth--;
        _loopBasicBlocksStack.Pop();

        if (destination is not null)
        {
            _basicBlockStatements.Add(new Assign(
                destination,
                new Use(bodyResult.ToOperand())));
        }

        return bodyResult;
    }

    private IExpressionResult LowerIf(IfExpressionExpression expression, IPlace? destination)
    {
        if (destination is null && expression.ValueUseful)
        {
            var localName = LocalName((uint)_locals.Count);
            _locals.Add(new MethodLocal(localName, null, GetTypeReference(expression.ResolvedType.NotNull())));
            destination = new Local(localName);
        }

        var valueOperand = LowerExpression(expression.IfExpression.CheckExpression, null).ToOperand();

        _controlFlowDepth++;

        var bodyBasicBlockId = new BasicBlockId("body");
        var afterBasicBlockId = new BasicBlockId("after");
        var elseBasicBlockId = expression.IfExpression.ElseBody is null ? afterBasicBlockId : new BasicBlockId("else");
        var elseIfBasicBlockIds = Enumerable.Range(0, expression.IfExpression.ElseIfs.Count).Select(x => new BasicBlockId($"elseIf{x}")).ToArray();

        _basicBlocks[^1].Terminator = new SwitchInt(
            valueOperand,
            new Dictionary<int, BasicBlockId>
            {
                { 0, elseIfBasicBlockIds.FirstOrDefault() ?? elseBasicBlockId }
            },
            bodyBasicBlockId);

        bodyBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
        LowerExpression(expression.IfExpression.Body.NotNull(), destination);

        foreach (var (i, elseIf) in expression.IfExpression.ElseIfs.Index())
        {
            _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);
            var basicBlockId = elseIfBasicBlockIds[i];
            basicBlockId.Id = GetNextEmptyBasicBlock().Id;

            var elseIfCheck = LowerExpression(elseIf.CheckExpression, null);

            var elseIfBodyBasicBlockId = new BasicBlockId("elseIfBody");

            _basicBlocks[^1].Terminator = new SwitchInt(
                elseIfCheck.ToOperand(),
                new Dictionary<int, BasicBlockId>
                {
                    { 0, i < elseIfBasicBlockIds.Length - 1 ? elseIfBasicBlockIds[i + 1] : elseBasicBlockId }
                },
                elseIfBodyBasicBlockId);

            elseIfBodyBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            LowerExpression(elseIf.Body.NotNull(), destination);
        }

        if (expression.IfExpression.ElseBody is not null)
        {
            _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);
            elseBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            LowerExpression(expression.IfExpression.ElseBody, destination);
        }

        afterBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

        _controlFlowDepth--;

        return destination is null ? new OperandResult(new UnitConstant()) : new PlaceResult(destination);
    }

    private BasicBlockId GetNextEmptyBasicBlock()
    {
        if (_basicBlocks[^1] is { Statements.Count: 0, Terminator: null, Id: var id })
        {
            return id;
        }

        _basicBlockStatements = [];
        id = new BasicBlockId($"bb{_basicBlocks.Count}");
        _basicBlocks.Add(new BasicBlock(id, _basicBlockStatements));

        return id;
    }

    private IExpressionResult LowerMatchPatterns(
            List<(IPattern Pattern, ExpressionValue Expression)> patterns,
            IExpressionResult accessExpression,
            ILoweredTypeReference valueType,
            IPlace? destination,
            BasicBlockId afterBasicBlockId)
    {
        var tree = BuildMatchTree(patterns, accessExpression, valueType);

        LowerMatchTree(tree, destination, afterBasicBlockId, afterBasicBlockId);

        return destination is not null ? new PlaceResult(destination) : new OperandResult(new UnitConstant());
    }

    private void LowerMatchTree(
        List<INode> tree,
        IPlace? destination,
        BasicBlockId otherwiseBasicBlockId,
        BasicBlockId afterBasicBlockId)
    {
        Debug.Assert(tree.Count > 0);

        var typeNodes = new List<TypeNode>();
        var discardNodes = new List<DiscardNode>();
        var variantNodes = new List<VariantNode>();

        foreach (var node in tree)
        {
            switch (node)
            {
                case DiscardNode discardNodeX:
                    {
                        discardNodes.Add(discardNodeX);
                        break;
                    }
                case TypeNode typeNode:
                    {
                        typeNodes.Add(typeNode);
                        break;
                    }
                case VariantNode variantNode:
                    {
                        variantNodes.Add(variantNode);
                        break;
                    }
                default:
                    throw new ArgumentOutOfRangeException(nameof(node));
            }
        }

        Debug.Assert(discardNodes.Count <= 1);

        if (discardNodes is [var firstDiscardNode])
        {
            if (firstDiscardNode.Branches.Count > 0)
            {
                Debug.Assert(firstDiscardNode.Expression is null);
                LowerMatchTree(firstDiscardNode.Branches, destination, otherwiseBasicBlockId, afterBasicBlockId);
                return;
            }

            if (variantNodes.Count == 0 && typeNodes.Count == 0)
            {
                foreach (var (variable, accessor) in GetAncestorVariableAssignments(firstDiscardNode))
                {
                    _basicBlockStatements.Add(
                        new Assign(GetLocalVariablePlace(variable), new Use(accessor.ToOperand())));
                }

                LowerExpression(firstDiscardNode.Expression.NotNull(), destination);
                return;
            }

            otherwiseBasicBlockId = new BasicBlockId("otherwise");
        }

        if (variantNodes.Count > 0)
        {
            var boxType = GetTypeReferenceBoxedType(variantNodes[0].ExpressionType);
            var type = variantNodes[0].Type;
            var accessor = variantNodes[0].Accessor;
            IPlace accessorPlace;
            if (accessor is PlaceResult(var placeValue))
            {
                accessorPlace = placeValue;
            }
            else if (accessor is OperandResult)
            {
                accessorPlace = ExpressionResultIntoPlace(accessor, type);
            }
            else
            {
                throw new UnreachableException();
            }

            if (boxType == BoxType.ManagedBox && accessorPlace is not Deref)
            {
                accessorPlace = new Field(new Deref(accessorPlace), "Value", ClassVariantName);
            }
            else if (boxType == BoxType.UnmanagedBox && accessorPlace is not Deref)
            {
                accessorPlace = new Deref(accessorPlace);
            }

            // if we have variant nodes, then all the nodes must be variant nodes (except for any discard nodes), and they must all be for the same type
            Debug.Assert(typeNodes.Count == 0);
            Debug.Assert(variantNodes.Skip(1).All(x => EqualTypeReferences(x.Type, type) && x.Accessor.Equals(accessor)));

            var dataType = GetDataType(type.DefinitionId);
            var caseResults = new Dictionary<int, BasicBlockId>();
            var lastBasicBlock = _basicBlocks[^1];
            lastBasicBlock.Terminator = new SwitchInt(
                new Copy(new Field(accessorPlace, VariantIdentifierFieldName, dataType.Variants[0].Name)),
                caseResults,
                otherwiseBasicBlockId);

            foreach (var variantNode in variantNodes)
            {
                _basicBlocks[^1].Terminator ??= new GoTo(afterBasicBlockId);

                var basicBlockId = GetNextEmptyBasicBlock();

                var variantIndex = dataType.Variants.Index().First(x => x.Item.Name == variantNode.VariantName).Index;
                caseResults[variantIndex] = basicBlockId;

                if (variantNode.Expression is not null)
                {
                    /*
                     if there is an expression and also branches, then the expression is treated as the otherwise case.
                     This is based on the assumption that redundant patterns are not processed here.
                     eg:
                     match (a) {
                        MyUnion::A(int) => 1,
                        MyUnion::A => 2
                     }
                     This will end up with like
                     TypeNode {
                        type: MyUnion,
                        branches: [
                            VariantNode {
                                variant: A,
                                expression: 2,
                                branches: [
                                    TypeNode {type: int, expression: 1}
                                ]
                            }
                        ]
                     }
                     */

                    if (variantNode.Branches.Count > 0)
                    {
                        otherwiseBasicBlockId = new BasicBlockId("after");
                    }
                    else
                    {
                        foreach (var (variable, variableAccessor) in GetAncestorVariableAssignments(variantNode))
                        {
                            _basicBlockStatements.Add(
                                new Assign(GetLocalVariablePlace(variable), new Use(variableAccessor.ToOperand())));
                        }
                        LowerExpression(variantNode.Expression.NotNull(), destination);
                    }
                }

                if (variantNode.Branches.Count > 0)
                {
                    LowerMatchTree(variantNode.Branches, destination, otherwiseBasicBlockId, afterBasicBlockId);

                    if (variantNode.Expression is not null)
                    {
                        _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);

                        otherwiseBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

                        foreach (var (variable, variableAccessor) in GetAncestorVariableAssignments(variantNode))
                        {
                            _basicBlockStatements.Add(
                                new Assign(GetLocalVariablePlace(variable), new Use(variableAccessor.ToOperand())));
                        }

                        LowerExpression(variantNode.Expression, destination);
                    }
                }
            }
        }

        if (typeNodes.Count > 0)
        {
            // for now there can only be a single type node. when interfaces are introduced and there are multiple type nodes, this will need a runtime check
            Debug.Assert(typeNodes.Count == 1);

            var typeNode = typeNodes[0];

            if (typeNode.Expression is not null)
            {
                /*
                 if there is an expression and also branches, then the expression is treated as the otherwise case.
                 This is based on the assumption that redundant patterns are not processed here.
                 eg:
                 match (a) {
                    MyUnion::A => 1,
                    MyUnion => 2
                 }
                 This will end up with like TypeNode {type: MyUnion, expression: 2, branches: [VariantNode{variant: A, expression: 1}]}
                 */

                if (typeNode.Branches.Count > 0)
                {
                    otherwiseBasicBlockId = new BasicBlockId("otherwise");
                }
                else
                {
                    foreach (var (variable, variableAccessor) in GetAncestorVariableAssignments(typeNode))
                    {
                        _basicBlockStatements.Add(
                            new Assign(GetLocalVariablePlace(variable), new Use(variableAccessor.ToOperand())));
                    }
                    LowerExpression(typeNode.Expression, destination);
                }
            }

            if (typeNode.Branches.Count > 0)
            {
                LowerMatchTree(typeNode.Branches, destination, otherwiseBasicBlockId, afterBasicBlockId);

                if (typeNode.Expression is not null)
                {
                    _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);
                    otherwiseBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

                    foreach (var (variable, variableAccessor) in GetAncestorVariableAssignments(typeNode))
                    {
                        _basicBlockStatements.Add(
                            new Assign(GetLocalVariablePlace(variable), new Use(variableAccessor.ToOperand())));
                    }
                    LowerExpression(typeNode.Expression, destination);
                }
            }
        }

        if (discardNodes is [var discardNode])
        {
            Debug.Assert(discardNode.Branches.Count == 0);
            _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);
            otherwiseBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            foreach (var (variable, variableAccessor) in GetAncestorVariableAssignments(discardNode))
            {
                _basicBlockStatements.Add(
                    new Assign(GetLocalVariablePlace(variable), new Use(variableAccessor.ToOperand())));
            }
            LowerExpression(discardNode.Expression.NotNull(), destination);
        }
    }

    private static IEnumerable<(TypeChecker.LocalVariable localVariable, IExpressionResult accessor)>
        GetAncestorVariableAssignments(INode node)
    {
        return node switch
        {
            { Ancestor: null, Variable: null } => [],
            { Ancestor: null, Variable: { } variable, Accessor: var accessor } => [(variable, accessor)],
            { Ancestor: { } ancestor, Variable: null } => GetAncestorVariableAssignments(ancestor),
            { Ancestor: { } ancestor, Variable: { } variable, Accessor: var accessor } => [(variable, accessor), .. GetAncestorVariableAssignments(ancestor)]
        };
    }

    private interface INode
    {
        IExpressionResult Accessor { get; }
        INode? Ancestor { get; }
        List<INode> Branches { get; }
        ExpressionValue? Expression { get; set; }
        TypeChecker.LocalVariable? Variable { get; }
    }

    private record TypeNode(
        INode? Ancestor,
        ILoweredTypeReference Type,
        IExpressionResult Accessor,
        List<INode> Branches,
        TypeChecker.LocalVariable? Variable) : INode
    {
        public ExpressionValue? Expression { get; set; }
    }

    private record VariantNode(
        INode? Ancestor,
        LoweredConcreteTypeReference Type,
        TypeChecker.ITypeReference ExpressionType,
        string VariantName,
        IExpressionResult Accessor,
        List<INode> Branches,
        TypeChecker.LocalVariable? Variable) : INode
    {
        public ExpressionValue? Expression { get; set; }
    }

    private record DiscardNode(
        INode? Ancestor,
        IExpressionResult Accessor,
        List<INode> Branches,
        TypeChecker.LocalVariable? Variable)
        : INode
    {
        public ExpressionValue? Expression { get; set; }
    }

    private List<INode> BuildMatchTree(IEnumerable<(IPattern Pattern, ExpressionValue Expression)> patterns, IExpressionResult accessExpression, ILoweredTypeReference valueType)
    {
        var rootNodes = new List<INode>();

        foreach (var (pattern, expression) in patterns.Where(x => !x.Pattern.IsRedundant))
        {
            var patternNode = CreateNodeFromPattern(ancestor: null, pattern, ref accessExpression, valueType);
            InsertNodeIntoMatchTree(rootNodes, patternNode, expression);
        }

        return rootNodes;
    }

    private IPlace ExpressionResultIntoPlace(IExpressionResult expressionResult, ILoweredTypeReference valueType)
    {
        if (expressionResult is PlaceResult(var placeValue))
        {
            return placeValue;
        }
        if (expressionResult is OperandResult(var operandValue))
        {
            var local = new MethodLocal(LocalName((uint)_locals.Count), null, valueType);
            _locals.Add(local);
            var place = new Local(local.CompilerGivenName);

            _basicBlockStatements.Add(new Assign(place, new Use(operandValue)));

            return place;
        }

        throw new UnreachableException();
    }

    private static void InsertNodeIntoMatchTree(List<INode> tree, INode patternNode, ExpressionValue expression)
    {
        // incoming nodes will either have one or 0 branches
        Debug.Assert(patternNode.Branches.Count <= 1);

        foreach (var node in tree.Where(node => AreNodesShallowEqual(node, patternNode)))
        {
            Debug.Assert(node.Accessor.Equals(patternNode.Accessor));
            if (patternNode.Branches.Count == 0)
            {
                Debug.Assert(node.Expression is null);
                node.Expression = expression;

                return;
            }

            InsertNodeIntoMatchTree(node.Branches, patternNode.Branches[0], expression);

            return;
        }
        tree.Add(patternNode);

        var leaf = GetNodeLeafs(patternNode).Single();
        Debug.Assert(leaf.Expression is null);
        leaf.Expression = expression;
    }

    private static bool AreNodesShallowEqual(INode left, INode right)
    {
        return (left, right) switch
        {
            (TypeNode typeNode, TypeNode patternTypeNode) => EqualTypeReferences(typeNode.Type, patternTypeNode.Type),
            (VariantNode variantNode, VariantNode patternVariantNode) => EqualTypeReferences(variantNode.Type,
                patternVariantNode.Type) && variantNode.VariantName == patternVariantNode.VariantName,
            (DiscardNode, DiscardNode) => true,
            _ => false
        };
    }

    private INode CreateNodeFromPattern(INode? ancestor, IPattern? pattern, ref IExpressionResult accessor, ILoweredTypeReference valueType)
    {
        switch (pattern)
        {
            case ClassPattern classPattern:
                {
                    var typeReference = GetTypeReference(classPattern.TypeReference.NotNull());
                    var concreteType = GetConcreteTypeReference(typeReference);

                    var variant = GetDataType(concreteType.DefinitionId)
                        .Variants[0];

                    var typeNode = new TypeNode(ancestor, concreteType, accessor, [], classPattern.Variable);

                    INode previousNode = typeNode;

                    IPlace accessorPlace;
                    if (accessor is PlaceResult(var placeValue))
                    {
                        accessorPlace = placeValue;
                    }
                    else if (accessor is OperandResult)
                    {
                        accessorPlace = ExpressionResultIntoPlace(accessor, valueType);
                        accessor = new PlaceResult(accessorPlace);
                    }
                    else
                    {
                        throw new UnreachableException();
                    }

                    if (valueType is LoweredPointer && accessorPlace is not Field(Deref, _, _))
                    {
                        accessorPlace = new Field(new Deref(accessorPlace), "Value", ClassVariantName);
                    }

                    // loop through the variant's fields rather that the field patterns so that we every branch has the same order and number of fields
                    foreach (var field in variant.Fields)
                    {
                        var fieldPattern =
                            classPattern.FieldPatterns.FirstOrDefault(x =>
                                x.FieldName.StringValue == field.Name)
                            ?? new FieldPattern(Token.Identifier(field.Name, SourceSpan.Default), new DiscardPattern(SourceRange.Default));

                        IExpressionResult fieldPlace = new PlaceResult(new Field(accessorPlace, fieldPattern.FieldName.StringValue, ClassVariantName));

                        var newNode = CreateNodeFromPattern(previousNode, fieldPattern.Pattern ??
                                                            new VariableDeclarationPattern(fieldPattern.FieldName,
                                                                SourceRange.Default, IsMut: false)
                                                            { Variable = fieldPattern.Variable },
                            ref fieldPlace,
                            field.Type);

                        var leaf = GetNodeLeafs(newNode).Single();

                        previousNode.Branches.Add(newNode);
                        previousNode = leaf;
                    }

                    return typeNode;
                }
            case DiscardPattern:
                return new DiscardNode(ancestor, accessor, [], null);
            case TypePattern typePattern:
                return new TypeNode(ancestor, GetConcreteTypeReference(GetTypeReference(typePattern.TypeReference.NotNull())), accessor, [], typePattern.Variable);
            case UnionClassVariantPattern unionClassVariantPattern:
                {
                    var typeReference = GetConcreteTypeReference(GetTypeReference(unionClassVariantPattern.TypeReference.NotNull()));
                    var typeNode = new TypeNode(ancestor, typeReference, accessor, [], null);

                    var node = new VariantNode(
                        typeNode,
                        typeReference,
                        unionClassVariantPattern.TypeReference.NotNull(),
                        unionClassVariantPattern.VariantName.StringValue,
                        accessor,
                        [],
                        unionClassVariantPattern.Variable);

                    typeNode.Branches.Add(node);

                    INode previousNode = node;

                    var variant = GetDataType(node.Type.NotNull().DefinitionId)
                        .Variants.First(x => x.Name == node.VariantName);

                    IPlace accessorPlace;
                    if (accessor is PlaceResult(var placeValue))
                    {
                        accessorPlace = placeValue;
                    }
                    else if (accessor is OperandResult)
                    {
                        accessorPlace = ExpressionResultIntoPlace(accessor, valueType);
                        accessor = new PlaceResult(accessorPlace);
                    }
                    else
                    {
                        throw new UnreachableException();
                    }

                    if (valueType is LoweredPointer && accessorPlace is not Field(Deref, _, _))
                    {
                        accessorPlace = new Field(new Deref(accessorPlace), "Value", ClassVariantName);
                    }

                    // loop through the variant's fields rather that the field patterns so that we every branch has the same order and number of fields
                    foreach (var field in variant.Fields.Where(x => x.Name != VariantIdentifierFieldName))
                    {
                        var fieldPattern =
                            unionClassVariantPattern.FieldPatterns.FirstOrDefault(x =>
                                x.FieldName.StringValue == field.Name)
                            ?? new FieldPattern(Token.Identifier(field.Name, SourceSpan.Default), new DiscardPattern(SourceRange.Default));

                        IExpressionResult fieldPlace = new PlaceResult(new Field(accessorPlace, fieldPattern.FieldName.StringValue, unionClassVariantPattern.VariantName.StringValue));

                        var newNode = CreateNodeFromPattern(previousNode, fieldPattern.Pattern ??
                                                            new VariableDeclarationPattern(fieldPattern.FieldName,
                                                                SourceRange.Default, IsMut: false)
                                                            { Variable = fieldPattern.Variable },
                            ref fieldPlace,
                            field.Type);

                        var leafs = GetNodeLeafs(newNode);
                        var leaf = leafs.Single();

                        previousNode.Branches.Add(newNode);
                        previousNode = leaf;
                    }

                    return typeNode;
                }
            case UnionTupleVariantPattern unionTupleVariantPattern:
                {
                    var typeReference = GetConcreteTypeReference(GetTypeReference(unionTupleVariantPattern.TypeReference.NotNull()));
                    var typeNode = new TypeNode(ancestor, typeReference, accessor, [], null);

                    var node = new VariantNode(
                        typeNode,
                        typeReference,
                        unionTupleVariantPattern.TypeReference.NotNull(),
                        unionTupleVariantPattern.VariantName.StringValue,
                        accessor,
                        [],
                        unionTupleVariantPattern.Variable);

                    var dataType = GetDataType(typeReference.DefinitionId);
                    var variant = dataType.Variants.First(x => x.Name == unionTupleVariantPattern.VariantName.StringValue);

                    typeNode.Branches.Add(node);

                    INode previousNode = node;

                    IPlace accessorPlace;
                    if (accessor is PlaceResult(var placeValue))
                    {
                        accessorPlace = placeValue;
                    }
                    else if (accessor is OperandResult)
                    {
                        accessorPlace = ExpressionResultIntoPlace(accessor, valueType);
                        accessor = new PlaceResult(accessorPlace);
                    }
                    else
                    {
                        throw new UnreachableException();
                    }

                    if (valueType is LoweredPointer && accessorPlace is not Field(Deref, _, _))
                    {
                        accessorPlace = new Field(new Deref(accessorPlace), "Value", ClassVariantName);
                    }

                    // tuple patterns have to have the same number of patterns and in the same order, so just loop through the param patterns
                    foreach (var (i, memberPattern) in unionTupleVariantPattern.TupleParamPatterns.Index())
                    {
                        IExpressionResult fieldPlace = new PlaceResult(new Field(accessorPlace, TupleElementName((uint)i), unionTupleVariantPattern.VariantName.StringValue));

                        var newNode = CreateNodeFromPattern(
                            previousNode,
                            memberPattern,
                            ref fieldPlace,
                            variant.Fields.First(x => x.Name == TupleElementName((uint)i)).Type);

                        var leafs = GetNodeLeafs(newNode);
                        var leaf = leafs.Single();

                        previousNode.Branches.Add(newNode);
                        previousNode = leaf;
                    }

                    return typeNode;
                }
            case UnionVariantPattern unionVariantPattern:
                {
                    var typeReference = GetConcreteTypeReference(GetTypeReference(unionVariantPattern.TypeReference.NotNull()));
                    var typeNode = new TypeNode(ancestor, typeReference, accessor, [], null);

                    var variantNode = new VariantNode(
                        typeNode,
                        typeReference,
                        unionVariantPattern.TypeReference.NotNull(),
                        unionVariantPattern.VariantName.NotNull().StringValue,
                        accessor,
                        [],
                        unionVariantPattern.Variable);

                    typeNode.Branches.Add(variantNode);

                    return typeNode;
                }
            case VariableDeclarationPattern variableDeclarationPattern:
                {
                    return new DiscardNode(ancestor, accessor, [], variableDeclarationPattern.Variable);
                }
            default:
                throw new UnreachableException();
        }
    }

    private static IEnumerable<INode> GetNodeLeafs(INode node)
    {
        return node.Branches.SelectMany(GetNodeLeafs).DefaultIfEmpty(node);
    }

    private IExpressionResult LowerMatch(MatchExpression e, IPlace? destination)
    {
        var type = GetTypeReference(e.ResolvedType.NotNull());

        if ((type is not LoweredConcreteTypeReference { DefinitionId: var defId } || defId != DefId.Unit) && destination is null && e.ValueUseful)
        {
            var localName = LocalName((uint)_locals.Count);
            _locals.Add(new MethodLocal(localName, null, type));
            destination = new Local(localName);
        }

        var accessResult = LowerExpression(e.Value, destination: null);

        var afterBasicBlockId = new BasicBlockId("after");

        var result = LowerMatchPatterns(
            [.. e.Arms.Select(x => (x.Pattern, x.Expression.NotNull()))],
            accessResult,
            GetTypeReference(e.Value.ValueType.NotNull()),
            destination,
            afterBasicBlockId);

        afterBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

        return result;
    }

    private IExpressionResult LowerMatchesPattern(
            IExpressionResult value,
            IPattern pattern,
            IPlace? destination)
    {
        var boolType = GetBuiltInTypeReference(DefId.Boolean);
        switch (pattern)
        {
            case DiscardPattern:
                {
                    if (destination is not null)
                    {
                        _basicBlockStatements.Add(new Assign(destination, new Use(new BoolConstant(true))));
                    }

                    return new OperandResult(new BoolConstant(true));
                }
            case VariableDeclarationPattern { Variable: var variable }:
                {
                    var localPlace = GetLocalVariablePlace(variable.NotNull());
                    _basicBlockStatements.Add(new Assign(localPlace, new Use(value.ToOperand())));

                    if (destination is not null)
                    {
                        _basicBlockStatements.Add(new Assign(destination, new Use(new BoolConstant(true))));
                    }

                    return new OperandResult(new BoolConstant(true));
                }
            case TypePattern { Variable: var variable, TypeReference: var typeReference }:
                {
                    var loweredTypeReference = GetConcreteTypeReference(GetTypeReference(typeReference.NotNull()));

                    if (variable is not null)
                    {
                        _basicBlockStatements.Add(new Assign(GetLocalVariablePlace(variable), new Use(value.ToOperand())));
                    }

                    if (destination is not null)
                    {
                        _basicBlockStatements.Add(new Assign(destination, new Use(new BoolConstant(true))));
                    }

                    return new OperandResult(new BoolConstant(true));
                }
            case UnionVariantPattern
            {
                Variable: var variable,
                TypeReference: var unionType,
                VariantName: var variantName
            }:
                {
                    IPlace? valuePlace = null;
                    if (variable is not null)
                    {
                        valuePlace = GetLocalVariablePlace(variable);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                    }

                    var boxedType = GetTypeReferenceBoxedType(unionType.NotNull());

                    var type = GetConcreteTypeReference(GetTypeReference(unionType.NotNull()));
                    var dataType = GetDataType(type.DefinitionId);
                    var (variantIndex, variant) = dataType.Variants.Index()
                        .First(x => x.Item.Name == variantName.NotNull().StringValue);

                    if (destination is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, boolType));
                        destination = new Local(localName);
                    }

                    if (value is PlaceResult { Value: var place })
                    {
                        // always prefer the original value place
                        valuePlace = place;
                    }
                    else if (valuePlace is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, type));
                        valuePlace = new Local(localName);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                        throw new NotImplementedException("I don't know if this is actually ever hit");
                    }

                    if (boxedType == BoxType.ManagedBox)
                    {
                        valuePlace = new Field(new Deref(valuePlace), "Value", ClassVariantName);
                    }
                    else if (boxedType == BoxType.UnmanagedBox)
                    {
                        valuePlace = new Deref(valuePlace);
                    }

                    _basicBlockStatements.Add(
                        new Assign(
                            destination,
                            new BinaryOperation(
                                new Copy(new Field(valuePlace, VariantIdentifierFieldName, variant.Name)),
                                new UIntConstant((uint)variantIndex, 2),
                                BinaryOperationKind.Equal)));

                    return new PlaceResult(destination);
                }
            case UnionTupleVariantPattern
            {
                VariantName: var variantName,
                Variable: var variable,
                TupleParamPatterns: var tupleParamPatterns,
                TypeReference: var unionType,
            }:
                {
                    IPlace? valuePlace = null;
                    if (variable is not null)
                    {
                        valuePlace = GetLocalVariablePlace(variable);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                    }

                    var boxedType = GetTypeReferenceBoxedType(unionType.NotNull());

                    var type = GetConcreteTypeReference(GetTypeReference(unionType.NotNull()));
                    var dataType = GetDataType(type.DefinitionId);
                    var (variantIndex, variant) = dataType.Variants.Index()
                        .First(x => x.Item.Name == variantName.NotNull().StringValue);

                    if (destination is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, boolType));
                        destination = new Local(localName);
                    }

                    if (value is PlaceResult { Value: var place })
                    {
                        // always prefer the original value place
                        valuePlace = place;
                    }
                    else if (valuePlace is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, type));
                        valuePlace = new Local(localName);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                        throw new NotImplementedException("I don't know if this is actually ever hit");
                    }

                    if (boxedType == BoxType.ManagedBox)
                    {
                        valuePlace = new Field(new Deref(valuePlace), "Value", ClassVariantName);
                    }
                    else if (boxedType == BoxType.UnmanagedBox)
                    {
                        valuePlace = new Deref(valuePlace);
                    }

                    _basicBlockStatements.Add(
                        new Assign(
                            destination,
                            new BinaryOperation(
                                new Copy(new Field(valuePlace, VariantIdentifierFieldName, variant.Name)),
                                new UIntConstant((uint)variantIndex, 2),
                                BinaryOperationKind.Equal)));

                    Debug.Assert(tupleParamPatterns.Count > 0);
                    var initialBasicBlock = _basicBlocks[^1];

                    GetNextEmptyBasicBlock();
                    var nextBasicBlock = _basicBlocks[^1];

                    var afterBasicBlockId = new BasicBlockId("after");

                    initialBasicBlock.Terminator = new SwitchInt(
                        new Copy(destination),
                        new Dictionary<int, BasicBlockId>
                        {
                        { 0, afterBasicBlockId }
                        },
                        nextBasicBlock.Id);

                    foreach (var (i, tupleParamPattern) in tupleParamPatterns.Index())
                    {
                        LowerMatchesPattern(
                            new PlaceResult(new Field(valuePlace, TupleElementName((uint)i), variant.Name)),
                            tupleParamPattern,
                            destination);

                        var nextBasicBlockId = GetNextEmptyBasicBlock();
                        if (i + 1 < tupleParamPatterns.Count)
                        {
                            nextBasicBlock.Terminator = new SwitchInt(
                                new Copy(destination),
                                new Dictionary<int, BasicBlockId>
                                {
                                { 0, afterBasicBlockId },
                                },
                                nextBasicBlockId);
                        }
                        else
                        {
                            nextBasicBlock.Terminator = new GoTo(nextBasicBlockId);
                        }

                        nextBasicBlock = _basicBlocks[^1];
                    }

                    afterBasicBlockId.Id = nextBasicBlock.Id.Id;

                    return new PlaceResult(destination);
                }
            case UnionClassVariantPattern
            {
                VariantName: var variantName,
                Variable: var variable,
                FieldPatterns: var fieldPatterns,
                TypeReference: var unionType,
            }:
                {
                    IPlace? valuePlace = null;
                    if (variable is not null)
                    {
                        valuePlace = GetLocalVariablePlace(variable);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                    }

                    var boxedType = GetTypeReferenceBoxedType(unionType.NotNull());
                    var type = GetConcreteTypeReference(GetTypeReference(unionType.NotNull()));
                    var dataType = GetDataType(type.DefinitionId);
                    var (variantIndex, variant) = dataType.Variants.Index()
                        .First(x => x.Item.Name == variantName.NotNull().StringValue);

                    if (destination is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, boolType));
                        destination = new Local(localName);
                    }

                    if (value is PlaceResult { Value: var place })
                    {
                        // always prefer the original value place
                        valuePlace = place;
                    }
                    else if (valuePlace is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, type));
                        valuePlace = new Local(localName);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                        throw new NotImplementedException("I don't know if this is actually ever hit");
                    }

                    if (boxedType == BoxType.ManagedBox)
                    {
                        valuePlace = new Field(new Deref(valuePlace), "Value", ClassVariantName);
                    }
                    else if (boxedType == BoxType.UnmanagedBox)
                    {
                        valuePlace = new Deref(valuePlace);
                    }

                    _basicBlockStatements.Add(
                        new Assign(
                            destination,
                            new BinaryOperation(
                                new Copy(new Field(valuePlace, VariantIdentifierFieldName, variant.Name)),
                                new UIntConstant((uint)variantIndex, 2),
                                BinaryOperationKind.Equal)));

                    if (fieldPatterns.Count == 0)
                    {
                        return new PlaceResult(destination);
                    }

                    var initialBasicBlock = _basicBlocks[^1];

                    GetNextEmptyBasicBlock();
                    var nextBasicBlock = _basicBlocks[^1];

                    var afterBasicBlockId = new BasicBlockId("after");

                    initialBasicBlock.Terminator = new SwitchInt(
                        new Copy(destination),
                        new Dictionary<int, BasicBlockId>
                        {
                        { 0, afterBasicBlockId }
                        },
                        nextBasicBlock.Id);

                    foreach (var (i, fieldPattern) in fieldPatterns.Index())
                    {
                        LowerMatchesPattern(
                            new PlaceResult(new Field(valuePlace, fieldPattern.FieldName.ToString(), variant.Name)),
                            fieldPattern.Pattern ??
                            new VariableDeclarationPattern(fieldPattern.FieldName, SourceRange.Default, IsMut: false) { Variable = fieldPattern.Variable.NotNull() },
                            destination);

                        var nextBasicBlockId = GetNextEmptyBasicBlock();
                        if (i + 1 < fieldPatterns.Count)
                        {
                            nextBasicBlock.Terminator = new SwitchInt(
                                new Copy(destination),
                                new Dictionary<int, BasicBlockId>
                                {
                                { 0, afterBasicBlockId },
                                },
                                nextBasicBlockId);
                        }
                        else
                        {
                            nextBasicBlock.Terminator = new GoTo(nextBasicBlockId);
                        }

                        nextBasicBlock = _basicBlocks[^1];
                    }

                    afterBasicBlockId.Id = nextBasicBlock.Id.Id;

                    return new PlaceResult(destination);
                }
            case ClassPattern
            {
                Variable: var variable,
                FieldPatterns: var fieldPatterns,
                TypeReference: var unionType,
            }:
                {
                    IPlace? valuePlace = null;
                    if (variable is not null)
                    {
                        valuePlace = GetLocalVariablePlace(variable);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                    }

                    var boxedType = GetTypeReferenceBoxedType(unionType.NotNull());
                    var type = GetConcreteTypeReference(GetTypeReference(unionType.NotNull()));

                    if (destination is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, boolType));
                        destination = new Local(localName);
                    }

                    if (value is PlaceResult { Value: var place })
                    {
                        // always prefer the original value place
                        valuePlace = place;
                    }
                    else if (valuePlace is null)
                    {
                        var localName = LocalName((uint)_locals.Count);
                        _locals.Add(new MethodLocal(localName, null, type));
                        valuePlace = new Local(localName);
                        _basicBlockStatements.Add(new Assign(valuePlace, new Use(value.ToOperand())));
                        throw new NotImplementedException("I don't know if this is actually ever hit");
                    }

                    if (boxedType == BoxType.ManagedBox)
                    {
                        valuePlace = new Field(new Deref(valuePlace), "Value", ClassVariantName);
                    }
                    else if (boxedType == BoxType.UnmanagedBox)
                    {
                        valuePlace = new Deref(valuePlace);
                    }

                    if (fieldPatterns.Count == 0)
                    {
                        _basicBlockStatements.Add(
                            new Assign(
                                destination,
                                new Use(new BoolConstant(true))));

                        return new PlaceResult(destination);
                    }

                    var afterBasicBlockId = new BasicBlockId("after");

                    foreach (var (i, fieldPattern) in fieldPatterns.Index())
                    {
                        LowerMatchesPattern(
                            new PlaceResult(new Field(valuePlace, fieldPattern.FieldName.ToString(), ClassVariantName)),
                            fieldPattern.Pattern ??
                            new VariableDeclarationPattern(fieldPattern.FieldName, SourceRange.Default, IsMut: false) { Variable = fieldPattern.Variable.NotNull() },
                            destination);

                        var basicBlock = _basicBlocks[^1];
                        var nextBasicBlockId = GetNextEmptyBasicBlock();
                        if (i + 1 < fieldPatterns.Count)
                        {
                            basicBlock.Terminator = new SwitchInt(
                                new Copy(destination),
                                new Dictionary<int, BasicBlockId>
                                {
                                { 0, afterBasicBlockId },
                                },
                                nextBasicBlockId);
                        }
                        else
                        {
                            basicBlock.Terminator = new GoTo(nextBasicBlockId);
                        }

                        afterBasicBlockId.Id = nextBasicBlockId.Id;
                    }

                    return new PlaceResult(destination);
                }
        }
        throw new NotImplementedException();
    }

    private IExpressionResult LowerMatches(
        MatchesExpression e,
        IPlace? destination)
    {
        var valueResult = LowerExpression(e.ValueExpression, destination: null);

        return LowerMatchesPattern(valueResult, e.Pattern.NotNull(), destination);
    }

    private enum BoxType
    {
        NotBoxed,
        ManagedBox,
        UnmanagedBox,
        Unknown
    }

    private BoxType GetTypeReferenceBoxedType(TypeChecker.ITypeReference typeReference)
    {
        return typeReference switch
        {
            TypeChecker.FunctionObject f => f.IsBoxed ? BoxType.ManagedBox : BoxType.NotBoxed,
            TypeChecker.GenericPlaceholder placeholder => PlaceholderCase(placeholder),
            TypeChecker.GenericTypeReference { ResolvedType: null } generic => PlaceholderCase(generic.OwnerType.TypeParameters.First(x => x.GenericName == generic.GenericName)),
            TypeChecker.GenericTypeReference { ResolvedType: { } resolvedType } => GetTypeReferenceBoxedType(resolvedType.NotNull()),
            TypeChecker.InstantiatedClass instantiatedClass => instantiatedClass.Boxed ? BoxType.ManagedBox : BoxType.NotBoxed,
            TypeChecker.InstantiatedUnion instantiatedUnion => instantiatedUnion.Boxed ? BoxType.ManagedBox : BoxType.NotBoxed,
            TypeChecker.UnspecifiedSizedIntType unspecifiedSizedIntType => unspecifiedSizedIntType.Boxed ? BoxType.ManagedBox : BoxType.NotBoxed,
            TypeChecker.UnknownInferredType { ResolvedType: var resolvedType } => GetTypeReferenceBoxedType(resolvedType.NotNull()),
            TypeChecker.UnknownType => throw new UnreachableException($"{typeReference.GetType()}"),
            TypeChecker.ArrayType arrayType => arrayType.Boxed ? BoxType.ManagedBox : BoxType.NotBoxed,
            TypeChecker.VariantOfType => BoxType.NotBoxed,
            TypeChecker.SelfTypeReference => _thisTypeReference is LoweredEphemeralPointer ? BoxType.UnmanagedBox : BoxType.ManagedBox,
            _ => throw new ArgumentOutOfRangeException(nameof(typeReference))
        };

        static BoxType PlaceholderCase(TypeChecker.GenericPlaceholder placeholder)
        {
            foreach (var constraint in placeholder.Constraints)
            {
                switch (constraint)
                {
                    case TypeChecker.UnboxedTypeConstraint:
                    case TypeChecker.UnboxedOfTypeConstraint:
                        return BoxType.NotBoxed;
                    case TypeChecker.BoxedTypeConstraint:
                    case TypeChecker.BoxedOfTypeConstraint:
                        return BoxType.ManagedBox;
                }
            }

            return BoxType.Unknown;
        }
    }

    private IExpressionResult LowerUnionClassVariantInitializer(
        UnionClassVariantInitializerExpression e,
        IPlace? destination)
    {
        var typeReference = GetTypeReference(e.ResolvedType.NotNull());

        DefId definitionId;
        switch (typeReference)
        {
            case LoweredConcreteTypeReference unboxedTypeReference:
                definitionId = unboxedTypeReference.DefinitionId;
                break;
            case LoweredPointer(LoweredConcreteTypeReference boxedValue):
                {
                    Debug.Assert(boxedValue.DefinitionId == DefId.BoxedValue);
                    definitionId = (boxedValue.TypeArguments[0] as LoweredConcreteTypeReference).NotNull().DefinitionId;
                    break;
                }
            default:
                throw new InvalidOperationException();
        }

        var dataType = _types[definitionId];

        var variantIdentifier = dataType.Variants.Index()
            .First(x => x.Item.Name == e.UnionInitializer.VariantIdentifier.StringValue).Index;

        return CreateObject(
            typeReference,
            e.UnionInitializer.VariantIdentifier.StringValue,
            e.UnionInitializer.FieldInitializers.Select(x =>
                new CreateObjectField(x.FieldName.StringValue, x.Value.NotNull().Value, GetTypeReference(x.Value.NotNull().DestinationType.NotNull())))
                .Prepend(new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)variantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16))),
            destination);
    }

    private PlaceResult LowerStaticMemberAccess(
            StaticMemberAccessExpression e,
            IPlace? destination)
    {
        switch (e.StaticMemberAccess.MemberType.NotNull())
        {
            case MemberType.Variant:
                {
                    var unionType = GetTypeReference(e.OwnerType.NotNull());

                    LoweredConcreteTypeReference concreteType;
                    switch (unionType)
                    {
                        case LoweredPointer(LoweredConcreteTypeReference pointerTo):
                            {
                                Debug.Assert(pointerTo.DefinitionId == DefId.BoxedValue);
                                concreteType = (pointerTo.TypeArguments[0] as LoweredConcreteTypeReference).NotNull();
                                break;
                            }
                        case LoweredConcreteTypeReference unboxedTypeReference:
                            concreteType = unboxedTypeReference;
                            break;
                        default:
                            throw new InvalidOperationException();
                    }

                    var dataType = _types[concreteType.DefinitionId];
                    var variantName = e.StaticMemberAccess.MemberName.NotNull().StringValue;
                    var (variantIdentifier, variant) = dataType.Variants.Index()
                        .First(x => x.Item.Name == variantName);

                    if (variant.Fields is [{ Name: VariantIdentifierFieldName }])
                    {
                        return CreateObject(
                            unionType,
                            variantName: e.StaticMemberAccess.MemberName.NotNull().StringValue,
                            [
                                new CreateObjectField(VariantIdentifierFieldName,
                                    new UIntConstant((ulong)variantIdentifier, 2),
                                    GetBuiltInTypeReference(DefId.UInt16))
                            ],
                            destination);
                    }

                    // we're statically accessing this variant, and there's at least one field. It must be a tuple variant
                    // because you can't access a class variant directly outside creating it. We're returning a
                    // function object for this tuple create function

                    if (e.ResolvedType is not TypeChecker.FunctionObject)
                    {
                        throw new InvalidOperationException($"Expected a function object, got a {e.ResolvedType?.GetType()}");
                    }

                    var fn = e.StaticMemberAccess.InstantiatedFunction.NotNull();

                    var functionObjectType =
                        GetTypeReference(e.ResolvedType.NotNull());

                    var noneVariantIdentifier = GetDataType(DefId.Option).Variants.Index().First(x => x.Item.Name == "None").Index;

                    var functionObjectPlace = CreateObject(
                        functionObjectType,
                        ClassVariantName,
                        [
                            new CreateObjectField(
                                "FunctionReference",
                                new FunctionPointerConstant(
                                    GetFunctionReference(fn)
                                ),
                                GetBuiltInTypeReference(DefId.MethodPointer)),
                            new CreateObjectField(
                                "FunctionParameter",
                                field => {
                                    CreateObject(
                                        new LoweredConcreteTypeReference(DefId.Option, [
                                            new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                        ]),
                                        "None",
                                        [new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)noneVariantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16))],
                                        field
                                    );
                                },
                                new LoweredConcreteTypeReference(DefId.Option, [
                                    new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                ])
                            ),
                        ],
                        destination);


                    return functionObjectPlace;
                }
            case MemberType.Function:
                {
                    var fn = e.StaticMemberAccess.InstantiatedFunction.NotNull();

                    var typeReference = GetTypeReference(e.ResolvedType.NotNull());

                    var noneVariantIdentifier = GetDataType(DefId.Option).Variants.Index().First(x => x.Item.Name == "None").Index;

                    var functionObjectPlace = CreateObject(
                        typeReference,
                        ClassVariantName,
                        [
                            new CreateObjectField(
                                "FunctionReference",
                                new FunctionPointerConstant(
                                    GetFunctionReference(fn)
                                ),
                                GetBuiltInTypeReference(DefId.MethodPointer)
                            ),
                            new CreateObjectField(
                                "FunctionParameter",
                                field => {
                                    CreateObject(
                                        new LoweredConcreteTypeReference(DefId.Option, [
                                            new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                        ]),
                                        "None",
                                        [new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)noneVariantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16))],
                                        field
                                    );
                                },
                                new LoweredConcreteTypeReference(DefId.Option, [
                                    new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                ])
                            )
                        ],
                        destination);


                    return functionObjectPlace;
                }
            case MemberType.Field:
                {
                    var staticField = new StaticField(
                        GetConcreteTypeReference(GetTypeReference(e.OwnerType.NotNull())),
                        e.StaticMemberAccess.MemberName.NotNull().StringValue);

                    if (destination is not null)
                    {
                        _basicBlockStatements.Add(new Assign(
                            destination,
                            new Use(new Copy(staticField))));
                    }

                    return new PlaceResult(destination ?? staticField);
                }
            default:
                throw new UnreachableException();
        }
    }

    private IExpressionResult LowerMemberAccess(
            MemberAccessExpression e,
            IPlace? destination)
    {
        var ownerResult = LowerExpression(e.MemberAccess.Owner, null);

        switch (e.MemberAccess.MemberType.NotNull())
        {
            case MemberType.Field:
                {
                    IPlace ownerPlace;

                    var ownerType = GetTypeReference(e.MemberAccess.OwnerType.NotNull());

                    switch (ownerResult)
                    {
                        case OperandResult { Value: var operand }:
                            {
                                var localName = LocalName((uint)_locals.Count);
                                _locals.Add(new MethodLocal(localName, null, ownerType));

                                ownerPlace = new Local(localName);

                                _basicBlockStatements.Add(new Assign(
                                    ownerPlace,
                                    new Use(operand)));
                                break;
                            }
                        case PlaceResult { Value: var place }:
                            ownerPlace = place;
                            break;
                        default:
                            throw new UnreachableException();
                    }

                    var boxedType = GetTypeReferenceBoxedType(e.MemberAccess.OwnerType.NotNull());
                    if (boxedType == BoxType.ManagedBox)
                    {
                        ownerPlace = new Field(new Deref(ownerPlace), "Value", ClassVariantName);
                    }
                    else if (boxedType == BoxType.UnmanagedBox)
                    {
                        ownerPlace = new Deref(ownerPlace);
                    }

                    var field = new Field(ownerPlace, e.MemberAccess.MemberName.NotNull().StringValue, ClassVariantName);

                    if (destination is not null)
                    {
                        _basicBlockStatements.Add(new Assign(
                            destination,
                            new Use(new Copy(field))));
                    }

                    return new PlaceResult(destination ?? field);
                }
            case MemberType.Function:
                {
                    var fn = e.MemberAccess.InstantiatedFunction.NotNull();

                    var functionObjectType =
                        GetTypeReference(e.ResolvedType.NotNull());

                    var someVariantIdentifier = GetDataType(DefId.Option).Variants.Index().First(x => x.Item.Name == "Some").Index;

                    var functionObjectPlace = CreateObject(
                        functionObjectType,
                        ClassVariantName,
                        [
                            new CreateObjectField("FunctionReference", new FunctionPointerConstant(
                                GetFunctionReference(fn)), GetBuiltInTypeReference(DefId.UInt16)),
                            new CreateObjectField(
                                "FunctionParameter",
                                field => {
                                    CreateObject(
                                        new LoweredConcreteTypeReference(DefId.Option, [
                                            new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                        ]),
                                        "Some",
                                        [
                                            new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)someVariantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16)),
                                            new CreateObjectField("Item0", ownerResult.ToOperand(), GetBuiltInTypeReference(DefId.RawPointer))
                                        ],
                                        field
                                    );
                                },
                                new LoweredConcreteTypeReference(DefId.Option, [
                                    new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                ])
                            )
                        ],
                        destination);


                    return functionObjectPlace;

                }
            case MemberType.Variant:
                throw new InvalidOperationException("Can never access a variant through instance member access");
            default:
                throw new UnreachableException($"{e.MemberAccess.MemberType}");
        }
    }

    private IExpressionResult LowerObjectInitializer(ObjectInitializerExpression objectInitializerExpression, IPlace? destination)
    {
        var typeReference = GetTypeReference(objectInitializerExpression.ResolvedType.NotNull());

        return CreateObject(
            typeReference,
            ClassVariantName,
            objectInitializerExpression.ObjectInitializer.FieldInitializers.Select(x =>
                new CreateObjectField(x.FieldName.StringValue, x.Value.NotNull().Value, GetTypeReference(x.Value.NotNull().DestinationType.NotNull()))),
            destination);
    }

    private sealed class CreateObjectField
    {
        public string FieldName { get; }
        public ILoweredTypeReference FieldType { get; }
        public IExpression? Expression { get; }
        public IOperand? Operand { get; }
        public Action<IPlace>? FieldAssignment { get; }

        public CreateObjectField(string fieldName, IExpression? expression, ILoweredTypeReference fieldType)
        {
            FieldName = fieldName;
            Expression = expression;
            FieldType = fieldType;
            Operand = null;
            FieldAssignment = null;
        }

        public CreateObjectField(string fieldName, IOperand operand, ILoweredTypeReference fieldType)
        {
            FieldName = fieldName;
            Operand = operand;
            FieldType = fieldType;
            Expression = null;
            FieldAssignment = null;
        }

        public CreateObjectField(string fieldName, Action<IPlace> fieldAssignment, ILoweredTypeReference fieldType)
        {
            FieldName = fieldName;
            FieldType = fieldType;
            Operand = null;
            Expression = null;
            FieldAssignment = fieldAssignment;
        }
    }

    private PlaceResult CreateObject(
        ILoweredTypeReference type,
        string variantName,
        IEnumerable<CreateObjectField> fields,
        IPlace? destination)
    {
        if (destination is null)
        {
            var localName = LocalName((uint)_locals.Count);
            _locals.Add(new MethodLocal(localName, null, type));
            destination = new Local(localName);
        }


        LoweredConcreteTypeReference concreteType;
        LoweredConcreteTypeReference? boxedValueType = null;
        switch (type)
        {
            case LoweredPointer(LoweredConcreteTypeReference pointerTo):
                {
                    Debug.Assert(pointerTo.DefinitionId == DefId.BoxedValue);
                    boxedValueType = pointerTo;
                    concreteType = (pointerTo.TypeArguments[0] as LoweredConcreteTypeReference).NotNull();
                    break;
                }
            case LoweredConcreteTypeReference x:
                {
                    concreteType = x;
                    break;
                }
            default:
                throw new InvalidOperationException(type.GetType().ToString());
        }

        var isBoxed = boxedValueType is not null;
        var returnValue = destination;

        if (isBoxed)
        {
            _basicBlocks[^1].Terminator = new MethodCall(
                new LoweredFunctionReference(DefId.Allocate, []),
                [new SizeOf(boxedValueType.NotNull())],
                destination,
                new BasicBlockId($"bb{_basicBlocks.Count}"));

            _basicBlockStatements = [];
            _basicBlocks.Add(new BasicBlock(new BasicBlockId($"bb{_basicBlocks.Count}"), _basicBlockStatements));

            returnValue = destination;
            destination = new Deref(destination);

            CreateObject(
                boxedValueType.NotNull(),
                ClassVariantName,
                // fields are empty because we create the object into them below
                fields: [],
                destination);

            CreateObject(
                new LoweredConcreteTypeReference(DefId.ObjectHeader, []),
                ClassVariantName,
                [],
                new Field(destination, "ObjectHeader", ClassVariantName));

            _basicBlockStatements.Add(new Assign(
                new Field(new Field(destination, "ObjectHeader", ClassVariantName), "TypeId", ClassVariantName),
                new Use(new TypeIdOf(concreteType))
            ));

            destination = new Field(destination, "Value", ClassVariantName);
        }

        _basicBlockStatements.Add(new Assign(
            destination,
            new CreateObject(concreteType)));

        foreach (var createObjectField in fields)
        {
            var field = new Field(destination, createObjectField.FieldName, variantName);
            if (createObjectField.Expression is { } expression)
            {
                LowerExpression(expression, field, createObjectField.FieldType);
            }
            else if (createObjectField.Operand is { } operand)
            {
                _basicBlockStatements.Add(new Assign(
                    field,
                    new Use(operand)));
            }
            else if (createObjectField.FieldAssignment is { } fieldAssignment)
            {
                fieldAssignment(field);
            }
        }

        return new PlaceResult(returnValue);
    }

    private IExpressionResult LowerTuple(TupleExpression tupleExpression, IPlace? destination)
    {
        if (tupleExpression.Values.Count == 1)
        {
            return LowerExpression(tupleExpression.Values[0], destination);
        }

        var typeReference = GetTypeReference(tupleExpression.ResolvedType.NotNull());

        return CreateObject(
            typeReference,
            ClassVariantName,
            tupleExpression.Values.Select((x, i) => new CreateObjectField(TupleElementName((uint)i), x.Value, GetTypeReference(x.DestinationType.NotNull()))),
            destination);
    }

    private IExpressionResult LowerReturn(MethodReturnExpression methodReturnExpression)
    {
        if (methodReturnExpression.MethodReturn.Expression is not null)
        {
            LowerExpression(methodReturnExpression.MethodReturn.Expression, new Local(ReturnValueLocalName));
        }

        if (_controlFlowDepth > 0)
        {
            _basicBlocks[^1].Terminator = new GoTo(new BasicBlockId(TempReturnBasicBlockId));
            GetNextEmptyBasicBlock();
        }
        else
        {
            GetNextEmptyBasicBlock();
            _basicBlocks[^1].Terminator = new Return();
        }

        return new OperandResult(new UnitConstant());
    }

    private IExpressionResult LowerMethodCall(MethodCallExpression e, IPlace? destination)
    {
        var instantiatedFunction = e.MethodCall.Method switch
        {
            MemberAccessExpression { MemberAccess.InstantiatedFunction: var fn } => fn,
            StaticMemberAccessExpression { StaticMemberAccess.InstantiatedFunction: var fn } => fn,
            ValueAccessorExpression { FunctionInstantiation: var fn } => fn,
            _ => null
        };

        // replace calls to sizeof to getting the size of the type
        if (instantiatedFunction is { FunctionId: var fnId } && fnId == DefId.Sizeof)
        {
            Debug.Assert(instantiatedFunction.TypeArguments.Count == 1);
            var typeArgument = GetTypeReference(instantiatedFunction.TypeArguments[0]);
            var value = new SizeOf(typeArgument);

            if (destination is not null)
            {
                _basicBlockStatements.Add(new Assign(
                    destination,
                    new Use(value)));
            }

            return new OperandResult(value);
        }

        // replace calls to type_id_of to getting the typeid
        if (instantiatedFunction is { FunctionId: var typeIdOfFnId } && typeIdOfFnId == DefId.TypeIdOf)
        {
            Debug.Assert(instantiatedFunction.TypeArguments.Count == 1);
            var typeArgument = GetTypeReference(instantiatedFunction.TypeArguments[0]);
            var value = new TypeIdOf(typeArgument);

            if (destination is not null)
            {
                _basicBlockStatements.Add(new Assign(
                    destination,
                    new Use(value)));
            }

            return new OperandResult(value);
        }

        var returnType = GetTypeReference(e.ResolvedType.NotNull());
        if (destination is null)
        {
            var localName = $"_local{_locals.Count}";
            var local = new MethodLocal(localName, null, returnType);
            _locals.Add(local);

            destination = new Local(localName);
        }

        IReadOnlyList<IOperand> originalArguments = [.. e.MethodCall.ArgumentList.Select(x => LowerExpression(x, destination: null).ToOperand())];

        var arguments = new List<IOperand>(e.MethodCall.ArgumentList.Count);
        IFunctionReference functionReference;

        // we're directly calling a method pointer
        if (e.MethodCall.Method.ResolvedType is TypeChecker.InstantiatedClass { Signature.Id: var resolvedTypeId }
            && resolvedTypeId == DefId.MethodPointer)
        {
            functionReference = new MethodPointerFunctionReference(LowerExpression(e.MethodCall.Method, destination: null, destinationType: null).ToOperand());

            arguments.AddRange(originalArguments);

            var nextBasicBlockId = new BasicBlockId("after");
            _basicBlocks[^1].Terminator = new MethodCall(
                functionReference, arguments, destination, nextBasicBlockId);

            nextBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            return new PlaceResult(destination);
        }

        // calling function object instead of normal function
        if (instantiatedFunction is null)
        {
            var functionObjectResult = LowerExpression(e.MethodCall.Method, destination: null, destinationType: null);

            var methodType = GetConcreteTypeReference(GetTypeReference(e.MethodCall.Method.ResolvedType.NotNull()));

            var isBoxed = GetTypeReferenceBoxedType(e.MethodCall.Method.ResolvedType.NotNull()) == BoxType.ManagedBox;

            functionReference = GetInstanceFunctionReference(
                    DefId.FunctionObject_Call(e.MethodCall.ArgumentList.Count),
                    isBoxed,
                    [],
                    methodType.TypeArguments);

            arguments.Add(functionObjectResult.ToOperand());

            arguments.AddRange(originalArguments);

            var nextBasicBlockId = new BasicBlockId("after");
            _basicBlocks[^1].Terminator = new MethodCall(
                functionReference, arguments, destination, nextBasicBlockId);

            nextBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            return new PlaceResult(destination);
        }

        var currentInstanceBoxed = _currentFunction.NotNull().LoweredMethod.InstanceBoxed;
        var callingSelfInstanceFunction = false;

        if (e.MethodCall.Method is MemberAccessExpression memberAccess)
        {
            var ownerType = memberAccess.MemberAccess.Owner.ValueType.NotNull();
            var owner = LowerExpression(memberAccess.MemberAccess.Owner, null);
            if (GetTypeReferenceBoxedType(ownerType) == BoxType.NotBoxed)
            {
                IPlace ownerPlace;
                if (owner is PlaceResult(var place))
                {
                    ownerPlace = place;
                }
                else
                {
                    var localName = $"_local{_locals.Count}";
                    _locals.Add(new MethodLocal(localName, null, new LoweredEphemeralPointer((GetTypeReference(ownerType) as LoweredConcreteTypeReference).NotNull())));
                    ownerPlace = new Local(localName);

                    _basicBlockStatements.Add(new Assign(ownerPlace, new Use(owner.ToOperand())));
                }

                arguments.Add(new AddressOf(ownerPlace));
            }
            else
            {
                arguments.Add(owner.ToOperand());
            }
        }
        else if (instantiatedFunction.Signature.AccessedOuterVariables.Count > 0
            && GetLoweredMethodBySignature(instantiatedFunction.Signature, currentInstanceBoxed) is { ClosureTypeId: { } closureTypeId })
        {
            var type = GetDataType(closureTypeId);

            var localName = LocalName((uint)_locals.Count);
            _locals.Add(new MethodLocal(
                localName,
                null,
                new LoweredPointer(BoxedValueType(new LoweredConcreteTypeReference(
                    type.Id,
                    [])))));
            CreateClosureObject(instantiatedFunction, currentInstanceBoxed, new Local(localName));
            arguments.Add(new Copy(new Local(localName)));
        }
        else if (instantiatedFunction is { IsStatic: false, OwnerType: not null })
        {
            callingSelfInstanceFunction = true;
            arguments.Add(new Copy(new Local(ParameterLocalName(parameterIndex: 0))));
        }

        functionReference = (currentInstanceBoxed, callingSelfInstanceFunction) switch
        {
            (_, false) => GetFunctionReference(instantiatedFunction),
            (InstanceBoxed.NotInstance, _) => GetFunctionReference(instantiatedFunction),
            _ => GetInstanceFunctionReference(instantiatedFunction, instanceIsBoxed: currentInstanceBoxed is InstanceBoxed.Boxed),
        };

        arguments.AddRange(originalArguments);

        {
            var nextBasicBlockId = new BasicBlockId("after");
            _basicBlocks[^1].Terminator = new MethodCall(functionReference, arguments, destination, nextBasicBlockId);
            nextBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            return new PlaceResult(destination);
        }
    }

    private void CreateClosureObject(TypeChecker.InstantiatedFunction instantiatedFunction, InstanceBoxed boxed, IPlace destination)
    {
        var closureTypeId = GetLoweredMethodBySignature(instantiatedFunction.Signature, boxed).ClosureTypeId.NotNull();

        var closureType = _types[closureTypeId];
        var closureTypeReference = new LoweredConcreteTypeReference(
                closureType.Id,
                []);

        CreateObject(
            new LoweredPointer(BoxedValueType(closureTypeReference)),
            ClassVariantName,
            [],
            destination);

        destination = new Field(new Deref(destination), "Value", ClassVariantName);

        Debug.Assert(_currentFunction.HasValue);

        var assignedFields = new HashSet<string>();

        foreach (var variable in instantiatedFunction.AccessedOuterVariables)
        {
            switch (variable)
            {
                case TypeChecker.LocalVariable localVariable:
                    {
                        if (localVariable.ContainingFunction != _currentFunction.Value.FunctionSignature)
                        {
                            Debug.Assert(localVariable.ContainingFunction is not null);

                            var localsTypeId = GetLoweredMethodBySignature(localVariable.ContainingFunction, _currentFunction.Value.LoweredMethod.InstanceBoxed).LocalsTypeId.NotNull();
                            var currentClosureTypeId = _currentFunction.Value.LoweredMethod.ClosureTypeId.NotNull();

                            var currentClosureType = _types[currentClosureTypeId];
                            var currentClosureTypeReference = new LoweredConcreteTypeReference(
                                    currentClosureType.Id,
                                    []);

                            Debug.Assert(
                                _currentFunction.Value.LoweredMethod.ParameterLocals[0].Type is LoweredPointer(var pointerTo)
                                    && EqualTypeReferences(pointerTo,
                                        BoxedValueType(currentClosureTypeReference)));

                            var otherLocalsType = _types[localsTypeId];

                            if (assignedFields.Add(otherLocalsType.Name))
                            {
                                _basicBlockStatements.Add(
                                    new Assign(
                                        new Field(destination, otherLocalsType.Name, ClassVariantName),
                                        new Use(new Copy(
                                            new Field(
                                                new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                                otherLocalsType.Name,
                                                ClassVariantName)))));
                            }

                            break;
                        }

                        var currentLocalsTypeId = _currentFunction.Value.LoweredMethod.LocalsTypeId.NotNull();

                        var localsType = _types[currentLocalsTypeId];

                        if (assignedFields.Add(localsType.Name))
                        {
                            _basicBlockStatements.Add(
                                new Assign(
                                    new Field(destination, localsType.Name, ClassVariantName),
                                    new Use(new Copy(new Local(LocalsObjectLocalName)))));
                        }

                        break;
                    }
                case TypeChecker.ThisVariable:
                case TypeChecker.FieldVariable:
                    {
                        Debug.Assert(_thisTypeReference is not null);

                        if (_currentFunction.Value.LoweredMethod.ClosureTypeId is { } currentClosureTypeId)
                        {
                            var currentClosureType = _types[currentClosureTypeId];
                            var currentClosureTypeReference = new LoweredConcreteTypeReference(
                                    currentClosureType.Id,
                                    []);

                            Debug.Assert(
                                _currentFunction.Value.LoweredMethod.ParameterLocals[0].Type is LoweredPointer(var pointerTo2)
                                && EqualTypeReferences(
                                    pointerTo2,
                                    BoxedValueType(currentClosureTypeReference)));

                            if (assignedFields.Add(ClosureThisFieldName))
                            {
                                _basicBlockStatements.Add(
                                    new Assign(
                                        new Field(
                                            destination,
                                            ClosureThisFieldName,
                                            ClassVariantName),
                                        new Use(new Copy(new Field(
                                            new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                            ThisParameterName,
                                            ClassVariantName)))));
                            }
                            break;
                        }

                        if (assignedFields.Add(ClosureThisFieldName))
                        {
                            _basicBlockStatements.Add(
                                new Assign(
                                    new Field(destination, ClosureThisFieldName, ClassVariantName),
                                    new Use(new Copy(new Local(ParameterLocalName(0))))));
                        }
                        break;
                    }
                case TypeChecker.FunctionSignatureParameter parameter:
                    {
                        if (parameter.ContainingFunction != _currentFunction.Value.FunctionSignature)
                        {
                            Debug.Assert(parameter.ContainingFunction is not null);
                            var localsTypeId = GetLoweredMethodBySignature(parameter.ContainingFunction, _currentFunction.Value.LoweredMethod.InstanceBoxed).LocalsTypeId.NotNull();
                            var currentClosureTypeId = _currentFunction.Value.LoweredMethod.ClosureTypeId.NotNull();

                            var currentClosureType = _types[currentClosureTypeId];
                            var currentClosureTypeReference = new LoweredConcreteTypeReference(
                                    currentClosureType.Id,
                                    []);

                            Debug.Assert(
                                _currentFunction.Value.LoweredMethod.ParameterLocals[0].Type is LoweredPointer(var pointerTo)
                                    && EqualTypeReferences(pointerTo,
                                        BoxedValueType(currentClosureTypeReference)));

                            var otherLocalsType = GetDataType(localsTypeId);

                            if (assignedFields.Add(otherLocalsType.Name))
                            {
                                _basicBlockStatements.Add(new Assign(
                                    new Field(destination, otherLocalsType.Name, ClassVariantName),
                                    new Use(new Copy(new Field(
                                        new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                        otherLocalsType.Name,
                                        ClassVariantName)))));
                            }

                            break;
                        }
                        var currentLocalsTypeId = _currentFunction.Value.LoweredMethod.LocalsTypeId.NotNull();
                        var localsType = GetDataType(currentLocalsTypeId);

                        if (assignedFields.Add(localsType.Name))
                        {
                            _basicBlockStatements.Add(new Assign(
                                new Field(destination, localsType.Name, ClassVariantName),
                                new Use(new Copy(new Local(LocalsObjectLocalName)))));
                        }

                        break;
                    }
            }
        }
    }

    private IExpressionResult LowerGrab(GrabExpression grabExpression, IPlace? destination)
    {
        return LowerExpression(grabExpression.Value.NotNull(), destination);
    }

    private IExpressionResult LowerBlock(BlockExpression blockExpression, IPlace? destination)
    {
        IExpressionResult? result = null;
        foreach (var innerExpression in blockExpression.Block.Expressions)
        {
            IPlace? localDestination = null;
            if (innerExpression.Value is GrabExpression)
            {
                localDestination = destination;
            }

            result = LowerExpression(innerExpression, destination: localDestination);
        }

        // if no result, then it must just be a unit constant
        result ??= new OperandResult(new UnitConstant());

        return result;
    }

    private IExpressionResult LowerFallOut(IExpression operand, IPlace? destination)
    {
        var value = LowerExpression(operand, destination: null, destinationType: null);

        var type = GetTypeReference(operand.ResolvedType.NotNull());
        var resultValuePlace = ExpressionResultIntoPlace(value, type);
        if (type is LoweredPointer)
        {
            resultValuePlace = new Field(new Deref(resultValuePlace), "Value", ClassVariantName);
        }

        var errBasicBlockId = new BasicBlockId("err");
        var okBasicBlockId = new BasicBlockId("ok");

        _controlFlowDepth++;

        _basicBlocks[^1].Terminator = new SwitchInt(
                new Copy(new Field(resultValuePlace, VariantIdentifierFieldName, "Ok")),
                new Dictionary<int, BasicBlockId>
                {
                    { 0, okBasicBlockId }
                },
                errBasicBlockId);

        var currentMethod = _currentFunction.NotNull().LoweredMethod;

        var returnTypeIsBoxed = currentMethod.ReturnValue.Type is LoweredPointer;

        var returnType = GetConcreteTypeReference(currentMethod.ReturnValue.Type);

        Debug.Assert(returnType.DefinitionId == DefId.Result);

        errBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
        _basicBlocks[^1].Terminator = new MethodCall(
            GetStaticFunctionReference(returnTypeIsBoxed ? DefId.Result_Create_Error : DefId.Result_Unboxed_Create_Error, [], returnType.TypeArguments),
            [new Copy(new Field(resultValuePlace, TupleElementName(0), "Error"))],
            new Local(ReturnValueLocalName),
            new BasicBlockId(TempReturnBasicBlockId));

        _controlFlowDepth--;

        okBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

        var okValueField = new Field(
            resultValuePlace,
            TupleElementName(0),
            "Ok");

        if (destination is not null)
        {
            _basicBlockStatements.Add(
                new Assign(destination, new Use(new Copy(okValueField))));
        }

        return new PlaceResult(destination ?? okValueField);
    }

    private IExpressionResult LowerUnaryOperator(UnaryOperatorExpression unaryOperatorExpression, IPlace? destination)
    {
        if (unaryOperatorExpression.UnaryOperator.OperatorType == UnaryOperatorType.FallOut)
        {
            return LowerFallOut(unaryOperatorExpression.UnaryOperator.Operand.NotNull().Value, destination);
        }
        if (unaryOperatorExpression.UnaryOperator.OperatorType == UnaryOperatorType.Decrement)
        {
            return LowerDecrement(unaryOperatorExpression.UnaryOperator.Operand.NotNull().Value, destination);
        }
        if (unaryOperatorExpression.UnaryOperator.OperatorType == UnaryOperatorType.Increment)
        {
            return LowerIncrement(unaryOperatorExpression.UnaryOperator.Operand.NotNull().Value, destination);
        }

        var valueOperand = LowerExpression(unaryOperatorExpression.UnaryOperator.Operand.NotNull(), destination: null).NotNull();

        if (destination is null)
        {
            var localName = $"_local{_locals.Count}";
            _locals.Add(new MethodLocal(localName, null, GetTypeReference(unaryOperatorExpression.ResolvedType.NotNull())));
            destination = new Local(localName);
        }

        _basicBlockStatements.Add(
            new Assign(
                destination,
                new UnaryOperation(valueOperand.ToOperand(), unaryOperatorExpression.UnaryOperator.OperatorType switch
                {
                    UnaryOperatorType.Not => UnaryOperationKind.Not,
                    UnaryOperatorType.Negate => UnaryOperationKind.Negate,
                    _ => throw new UnreachableException()
                })));

        return new PlaceResult(destination);
    }

    private IExpressionResult LowerDecrement(IExpression operand, IPlace? destination)
    {
        /*
        {
            var b = a;
            a = a - 1;
            grab b;
        }
        */

        var type = GetTypeReference(operand.ResolvedType.NotNull());
        var isSigned = IsIntSigned(operand.ResolvedType);
        var size = GetIntSize(operand.ResolvedType);

        var constant = isSigned
            ? (IOperand)new IntConstant(1, ByteSize: size)
            : new UIntConstant(1, ByteSize: size);

        var operandResult = LowerExpression(operand, destination: null, destinationType: null);

        if (destination is null)
        {
            var localName = $"_local{_locals.Count}";
            var local = new MethodLocal(localName, null, type);
            _locals.Add(local);

            destination = new Local(localName);
        }

        _basicBlockStatements.Add(new Assign(destination, new Use(operandResult.ToOperand())));

        if (operandResult is PlaceResult(var place))
        {
            _basicBlockStatements.Add(
                new Assign(
                    place,
                    new BinaryOperation(
                        new Copy(place),
                        constant,
                        BinaryOperationKind.Subtract)));
        }
        else
        {
            // I think?
            throw new UnreachableException();
        }

        return new PlaceResult(destination);
    }

    private IExpressionResult LowerIncrement(IExpression operand, IPlace? destination)
    {
        /*
        {
            var b = a;
            a = a + 1;
            grab b;
        }
        */

        var type = GetTypeReference(operand.ResolvedType.NotNull());
        var isSigned = IsIntSigned(operand.ResolvedType);
        var size = GetIntSize(operand.ResolvedType);

        var constant = isSigned
            ? (IOperand)new IntConstant(1, ByteSize: size)
            : new UIntConstant(1, ByteSize: size);

        var operandResult = LowerExpression(operand, destination: null, destinationType: null);

        if (destination is null)
        {
            var localName = $"_local{_locals.Count}";
            var local = new MethodLocal(localName, null, type);
            _locals.Add(local);

            destination = new Local(localName);
        }

        _basicBlockStatements.Add(new Assign(destination, new Use(operandResult.ToOperand())));

        if (operandResult is PlaceResult(var place))
        {
            _basicBlockStatements.Add(
                new Assign(
                    place,
                    new BinaryOperation(
                        new Copy(place),
                        constant,
                        BinaryOperationKind.Add)));
        }
        else
        {
            // I think?
            throw new UnreachableException();
        }

        return new PlaceResult(destination);
    }

    private IExpressionResult LowerValueAccessor(ValueAccessorExpression e, IPlace? destination)
    {
        if (e is { ValueAccessor.AccessType: ValueAccessType.Variable, FunctionInstantiation: { } fn })
        {
            // function access already assigns the value to destination, so handle it separately
            return FunctionAccess(fn, (e.ResolvedType as TypeChecker.FunctionObject).NotNull(),
                destination);
        }

        var operand = e switch
        {
            {
                ValueAccessor:
                {
                    AccessType: ValueAccessType.Literal,
                    Token: StringToken { Type: TokenType.StringLiteral, StringValue: var stringLiteral }
                }
            } => new OperandResult(new StringConstant(stringLiteral)),
            {
                ValueAccessor:
                {
                    AccessType: ValueAccessType.Literal,
                    Token: StringToken { Type: TokenType.CharLiteral, StringValue: var charLiteral }
                }
            } => new OperandResult(new CharConstant(charLiteral.Single())),
            { ValueAccessor: { AccessType: ValueAccessType.Literal, Token: IntToken { Type: TokenType.IntLiteral, SignedValue: var intValue, UnsignedValue: var uintValue } }, ResolvedType: var resolvedType } =>
                new OperandResult(IsIntSigned(resolvedType.NotNull())
                    ? new IntConstant(intValue ?? (long)uintValue.NotNull(), GetIntSize(resolvedType))
                    : new UIntConstant(uintValue ?? (ulong)intValue.NotNull(), GetIntSize(resolvedType))),
            { ValueAccessor: { AccessType: ValueAccessType.Literal, Token.Type: TokenType.True } } => new OperandResult(new BoolConstant(true)),
            { ValueAccessor: { AccessType: ValueAccessType.Literal, Token.Type: TokenType.False } } => new OperandResult(new BoolConstant(false)),
            { ValueAccessor.AccessType: ValueAccessType.Variable, ReferencedVariable: { } variable } => VariableAccess(variable),
            { ValueAccessor: { AccessType: ValueAccessType.Variable, Token.Type: TokenType.Todo } } => TodoCase(),
            _ => throw new UnreachableException($"{e}")
        };

        if (destination is not null)
        {
            _basicBlockStatements.Add(new Assign(destination, new Use(operand.ToOperand())));
        }

        return operand;

        IExpressionResult TodoCase()
        {
            if (destination is null)
            {
                var localName = $"_local{_locals.Count}";
                var local = new MethodLocal(localName, null, new LoweredConcreteTypeReference(DefId.Unit, []));
                _locals.Add(local);

                destination = new Local(localName);
            }

            var functionReference = GetStaticFunctionReference(DefId.Panic, [], []);

            var nextBasicBlockId = new BasicBlockId("after");
            _basicBlocks[^1].Terminator = new MethodCall(functionReference, [], destination, nextBasicBlockId);
            nextBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

            return new PlaceResult(destination);
        }

        IExpressionResult FunctionAccess(
                TypeChecker.InstantiatedFunction innerFn,
                TypeChecker.FunctionObject typeReference,
                IPlace? innerDestination)
        {
            var functionObjectParameters = new List<CreateObjectField>
            {
                new ("FunctionReference",
                    new FunctionPointerConstant(
                        GetFunctionReference(innerFn)), GetBuiltInTypeReference(DefId.MethodPointer))
            };

            var currentInstanceBoxed = _currentFunction.NotNull().LoweredMethod.InstanceBoxed;

            if (GetLoweredMethodBySignature(innerFn.Signature, currentInstanceBoxed).ClosureTypeId is { } closureTypeId)
            {
                var dataType = GetDataType(closureTypeId).NotNull();

                var localName = LocalName((uint)_locals.Count);

                // todo - I think closure type might be able to be generic, so will need to pass in all type parameters here
                _locals.Add(new MethodLocal(localName, null, new LoweredPointer(BoxedValueType(new LoweredConcreteTypeReference(
                    dataType.Id,
                    [])))));

                CreateClosureObject(innerFn, currentInstanceBoxed, new Local(localName));

                var someVariantIdentifier = GetDataType(DefId.Option).Variants.Index().First(x => x.Item.Name == "Some").Index;

                functionObjectParameters.Add(
                    new CreateObjectField(
                        "FunctionParameter",
                        field =>
                        {
                            CreateObject(
                                new LoweredConcreteTypeReference(DefId.Option, [
                                    new LoweredConcreteTypeReference(DefId.RawPointer, [])
                                ]),
                                "Some",
                                [
                                    new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)someVariantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16)),
                                    new CreateObjectField("Item0", new Copy(new Local(localName)), GetBuiltInTypeReference(DefId.RawPointer))
                                ],
                                field
                            );
                        },
                        new LoweredConcreteTypeReference(DefId.Option, [
                            new LoweredConcreteTypeReference(DefId.RawPointer, [])
                        ])));
            }
            else if (innerFn is { IsStatic: false, OwnerType: not null })
            {

                var someVariantIdentifier = GetDataType(DefId.Option).Variants.Index().First(x => x.Item.Name == "Some").Index;

                functionObjectParameters.Add(new CreateObjectField(
                    "FunctionParameter",
                    field =>
                    {
                        CreateObject(
                            new LoweredConcreteTypeReference(DefId.Option, [
                                new LoweredConcreteTypeReference(DefId.RawPointer, [])
                            ]),
                            "Some",
                            [
                                new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)someVariantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16)),
                                new CreateObjectField("Item0", new Copy(new Local(ParameterLocalName(0))), GetBuiltInTypeReference(DefId.RawPointer))
                            ],
                            field
                        );
                    },
                    new LoweredConcreteTypeReference(DefId.Option, [
                        new LoweredConcreteTypeReference(DefId.RawPointer, [])
                    ])
                ));
            }
            else
            {
                var noneVariantIdentifier = GetDataType(DefId.Option).Variants.Index().First(x => x.Item.Name == "None").Index;

                functionObjectParameters.Add(new CreateObjectField(
                    "FunctionParameter",
                    field =>
                    {
                        CreateObject(
                            new LoweredConcreteTypeReference(DefId.Option, [
                                new LoweredConcreteTypeReference(DefId.RawPointer, [])
                            ]),
                            "None",
                            [new CreateObjectField(VariantIdentifierFieldName, new UIntConstant((ulong)noneVariantIdentifier, 2), GetBuiltInTypeReference(DefId.UInt16))],
                            field
                        );
                    },
                    new LoweredConcreteTypeReference(DefId.Option, [
                        new LoweredConcreteTypeReference(DefId.RawPointer, [])
                    ])
                ));
            }

            return CreateObject(
                GetTypeReference(typeReference),
                ClassVariantName,
                functionObjectParameters,
                innerDestination);
        }

        IExpressionResult VariableAccess(
            TypeChecker.IVariable variable)
        {
            switch (variable)
            {
                case TypeChecker.LocalVariable localVariable:
                    {
                        return new PlaceResult(GetLocalVariablePlace(localVariable));
                    }
                case TypeChecker.ThisVariable thisVariable:
                    {
                        Debug.Assert(_currentFunction is not null);
                        Debug.Assert(_thisTypeReference is not null);

                        if (thisVariable.ReferencedInClosure
                                && _currentFunction.Value.LoweredMethod.ClosureTypeId is not null)
                        {
                            var closureType = _types[_currentFunction.Value.LoweredMethod.ClosureTypeId];
                            var closureTypeReference = new LoweredConcreteTypeReference(
                                        closureType.Id,
                                        []);

                            Debug.Assert(EqualTypeReferences(_thisTypeReference.NotNull(), new LoweredPointer(BoxedValueType(_currentTypeReference__.NotNull()))));

                            return new PlaceResult(
                                new Field(
                                    new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                    ClosureThisFieldName,
                                    ClassVariantName));
                        }

                        IPlace thisPlace = new Local(ParameterLocalName(0));

                        if (_thisTypeReference.NotNull() is LoweredEphemeralPointer)
                        {
                            thisPlace = new Deref(thisPlace);
                        }

                        return new PlaceResult(thisPlace);
                    }
                case TypeChecker.FieldVariable fieldVariable
                    when fieldVariable.ContainingSignature.Id == _currentTypeReference__?.DefinitionId
                        && _currentFunction is not null:
                    {
                        if (fieldVariable.IsStaticField)
                        {
                            return new PlaceResult(new StaticField(_currentTypeReference__, fieldVariable.Name.StringValue));
                        }

                        if (_currentFunction.Value.LoweredMethod.ClosureTypeId is not null)
                        {
                            var loweredMethod = _currentFunction.Value.LoweredMethod;
                            var closureType = _types[loweredMethod.ClosureTypeId];
                            var closureTypeReference = new LoweredConcreteTypeReference(closureType.Id, []);

                            // we're a closure, so reference the value through the "this" field
                            // of the closure type
                            Debug.Assert(loweredMethod.ParameterLocals.Count > 0);
                            Debug.Assert(
                                loweredMethod.ParameterLocals[0].Type is LoweredPointer(var pointerTo2)
                                &&
                                    EqualTypeReferences(
                                        pointerTo2,
                                        BoxedValueType(closureTypeReference)),
                                    loweredMethod.ParameterLocals[0].Type.ToString() + ", " + closureTypeReference.ToString());

                            return new PlaceResult(new Field(
                                new Field(new Deref(new Field(
                                    new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                    ClosureThisFieldName,
                                    ClassVariantName)), "Value", ClassVariantName),
                                fieldVariable.Name.StringValue,
                                ClassVariantName)
                            );
                        }

                        if (EqualTypeReferences(_thisTypeReference.NotNull(), new LoweredPointer(BoxedValueType(_currentTypeReference__.NotNull()))))
                        {
                            return new PlaceResult(
                                new Field(
                                    new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                    fieldVariable.Name.StringValue,
                                    ClassVariantName));
                        }

                        Debug.Assert(_thisTypeReference is LoweredEphemeralPointer, _thisTypeReference.ToString() + _thisTypeReference.GetType().ToString() + _currentFunction.NotNull().LoweredMethod.Id.FullName);

                        return new PlaceResult(
                            new Field(
                                new Deref(new Local(ParameterLocalName(0))),
                                fieldVariable.Name.StringValue,
                                ClassVariantName));
                    }
                case TypeChecker.FunctionSignatureParameter argument:
                    {
                        Debug.Assert(_currentFunction is not null);

                        var argumentIndex = argument.ParameterIndex;
                        if (!argument.ReferencedInClosure)
                        {
                            if (argument.ContainingFunction.AccessedOuterVariables.Count > 0
                                    || (argument.ContainingFunction.OwnerType is not null
                                        && !argument.ContainingFunction.IsStatic))
                            {
                                argumentIndex++;
                            }

                            IPlace place = new Local(ParameterLocalName(argumentIndex));

                            return new PlaceResult(place);
                        }

                        var currentFunction = _currentFunction.NotNull();
                        var containingFunction = argument.ContainingFunction.NotNull();
                        var containingFunctionLocals = _types[GetLoweredMethodBySignature(containingFunction, currentFunction.LoweredMethod.InstanceBoxed).LocalsTypeId.NotNull()];
                        if (containingFunction.Id == currentFunction.FunctionSignature.Id)
                        {
                            return new PlaceResult(new Field(new Field(new Deref(new Local(LocalsObjectLocalName)), "Value", ClassVariantName), argument.Name.StringValue,
                                ClassVariantName));
                        }

                        return new PlaceResult(
                            new Field(
                                new Field(new Deref(
                                    new Field(
                                        new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                                        containingFunctionLocals.Name,
                                        ClassVariantName)
                                ), "Value", ClassVariantName),
                                argument.Name.StringValue,
                                ClassVariantName)
                        );
                    }
            }

            throw new UnreachableException($"{variable.GetType()}");
        }
    }

    private IPlace GetLocalVariablePlace(TypeChecker.LocalVariable variable)
    {
        if (!variable.ReferencedInClosure)
        {
            var local = _locals.First(x => x.UserGivenName == variable.Name.StringValue);
            return new Local(local.CompilerGivenName);
        }

        var currentFunction = _currentFunction.NotNull();
        var containingFunction = variable.ContainingFunction.NotNull();
        var containingFunctionLocals = _types[GetLoweredMethodBySignature(containingFunction, currentFunction.LoweredMethod.InstanceBoxed).LocalsTypeId.NotNull()];
        if (containingFunction.Id == currentFunction.FunctionSignature.Id)
        {
            return new Field(
                new Field(new Deref(new Local(LocalsObjectLocalName)), "Value", ClassVariantName),
                variable.Name.StringValue,
                ClassVariantName);
        }

        return new Field(
            new Field(new Deref(new Field(
                new Field(new Deref(new Local(ParameterLocalName(0))), "Value", ClassVariantName),
                containingFunctionLocals.Name,
                ClassVariantName)), "Value", ClassVariantName),
            variable.Name.StringValue,
            ClassVariantName);
    }

    private static byte GetIntSize(TypeChecker.ITypeReference type)
    {
        if (type is TypeChecker.UnspecifiedSizedIntType unspecifiedSizedIntType)
        {
            type = unspecifiedSizedIntType.ResolvedIntType.NotNull();
        }
        if (type is not TypeChecker.InstantiatedClass klass)
        {
            throw new InvalidOperationException($"{type} must be instantiated class");
        }
        var typeId = klass.Signature.Id;
        if (typeId == DefId.Int64 || typeId == DefId.UInt64)
        {
            return 8;
        }

        if (typeId == DefId.Int32 || typeId == DefId.UInt32)
        {
            return 4;
        }

        if (typeId == DefId.Int16 || typeId == DefId.UInt16)
        {
            return 2;
        }

        if (typeId == DefId.Int8 || typeId == DefId.UInt8)
        {
            return 1;
        }

        throw new UnreachableException();
    }

    private static bool IsIntSigned(TypeChecker.ITypeReference type)
    {
        if (type is TypeChecker.UnspecifiedSizedIntType unspecifiedSizedIntType)
        {
            type = unspecifiedSizedIntType.ResolvedIntType.NotNull();
        }

        if (type is not TypeChecker.InstantiatedClass klass)
        {
            throw new InvalidOperationException($"{type} must be instantiated class");
        }
        var typeId = klass.Signature.Id;
        if (new[] { DefId.Int8, DefId.Int16, DefId.Int32, DefId.Int64 }.Contains(typeId))
        {
            return true;
        }
        if (new[] { DefId.UInt8, DefId.UInt16, DefId.UInt32, DefId.UInt64 }.Contains(typeId))
        {
            return false;
        }

        throw new UnreachableException();
    }

    private IExpressionResult LowerVariableDeclaration(VariableDeclarationExpression e)
    {
        var result = new OperandResult(new UnitConstant());

        var variableName = e.VariableDeclaration.Variable.NotNull()
            .Name.StringValue;

        var referencedInClosure = e.VariableDeclaration.Variable!.ReferencedInClosure;

        if (e.VariableDeclaration.Value is null)
        {
            // noop
            return result;
        }

        if (!referencedInClosure)
        {
            var variable = _locals.First(x =>
                x.UserGivenName == e.VariableDeclaration.Variable.NotNull().Name.StringValue);
            LowerExpression(e.VariableDeclaration.Value, destination: new Local(variable.CompilerGivenName));
            return result;
        }

        LowerExpression(e.VariableDeclaration.Value, destination: new Field(new Field(new Deref(new Local(LocalsObjectLocalName)), "Value", ClassVariantName), FieldName: variableName, ClassVariantName));

        return result;
    }

    private PlaceResult LowerBinaryExpression(BinaryOperatorExpression binaryOperatorExpression, IPlace? destination)
    {
        if (binaryOperatorExpression.BinaryOperator.OperatorType == BinaryOperatorType.ValueAssignment)
        {
            var leftResult = LowerExpression(binaryOperatorExpression.BinaryOperator.Left.NotNull(), destination: null);
            if (leftResult is not PlaceResult { Value: var leftPlace })
            {
                throw new InvalidOperationException("Value Assignment left operand must be a place");
            }

            LowerExpression(binaryOperatorExpression.BinaryOperator.Right.NotNull(), destination: leftPlace);

            if (destination is not null)
            {
                _basicBlockStatements.Add(new Assign(destination, new Use(new Copy(leftPlace))));
            }

            return new PlaceResult(destination ?? leftPlace);
        }

        if (destination is null)
        {
            var localName = $"_local{_locals.Count}";
            _locals.Add(new MethodLocal(localName, null, GetTypeReference(binaryOperatorExpression.ResolvedType.NotNull())));
            destination = new Local(localName);
        }

        switch (binaryOperatorExpression.BinaryOperator.OperatorType)
        {
            case BinaryOperatorType.BooleanAnd:
                {
                    var leftOperand = LowerExpression(binaryOperatorExpression.BinaryOperator.Left.NotNull(), null).NotNull();

                    var trueBasicBlockId = new BasicBlockId("true");
                    var falseBasicBlockId = new BasicBlockId("false");
                    var afterBasicBlockId = new BasicBlockId("after");

                    _basicBlocks[^1].Terminator = new SwitchInt(
                        leftOperand.ToOperand(),
                        new Dictionary<int, BasicBlockId>
                        {
                        { 0, falseBasicBlockId }
                        },
                        trueBasicBlockId);

                    trueBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

                    _controlFlowDepth++;
                    var rightOperand = LowerExpression(binaryOperatorExpression.BinaryOperator.Right.NotNull(), destination: null)
                        .NotNull();
                    _controlFlowDepth--;

                    _basicBlockStatements.Add(new Assign(destination, new Use(rightOperand.ToOperand())));
                    _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);

                    falseBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
                    _basicBlockStatements.Add(new Assign(destination, new Use(new BoolConstant(false))));
                    _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);

                    afterBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
                    break;
                }
            case BinaryOperatorType.BooleanOr:
                {
                    var leftOperand = LowerExpression(binaryOperatorExpression.BinaryOperator.Left.NotNull(), destination: null).NotNull();

                    var falseBasicBlockId = new BasicBlockId("false");
                    var trueBasicBlockId = new BasicBlockId("true");
                    var afterBasicBlockId = new BasicBlockId("after");

                    _basicBlocks[^1].Terminator = new SwitchInt(
                        leftOperand.ToOperand(),
                        new Dictionary<int, BasicBlockId>
                        {
                        { 0, falseBasicBlockId }
                        },
                        trueBasicBlockId);

                    falseBasicBlockId.Id = GetNextEmptyBasicBlock().Id;

                    _controlFlowDepth++;
                    var rightOperand = LowerExpression(binaryOperatorExpression.BinaryOperator.Right.NotNull(), destination: null)
                        .NotNull();
                    _controlFlowDepth--;
                    _basicBlockStatements.Add(new Assign(destination, new Use(rightOperand.ToOperand())));
                    _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);

                    trueBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
                    _basicBlockStatements.Add(new Assign(destination, new Use(new BoolConstant(true))));
                    _basicBlocks[^1].Terminator = new GoTo(afterBasicBlockId);

                    afterBasicBlockId.Id = GetNextEmptyBasicBlock().Id;
                    break;
                }
            default:
                {
                    var leftOperand = LowerExpression(binaryOperatorExpression.BinaryOperator.Left.NotNull(), destination: null).NotNull();
                    var rightOperand = LowerExpression(binaryOperatorExpression.BinaryOperator.Right.NotNull(), destination: null).NotNull();

                    var binaryOperatorKind = binaryOperatorExpression.BinaryOperator.OperatorType switch
                    {
                        BinaryOperatorType.LessThan => BinaryOperationKind.LessThan,
                        BinaryOperatorType.LessThanOrEqual => BinaryOperationKind.LessThanOrEqual,
                        BinaryOperatorType.GreaterThan => BinaryOperationKind.GreaterThan,
                        BinaryOperatorType.GreaterThanOrEqual => BinaryOperationKind.GreaterThanOrEqual,
                        BinaryOperatorType.Plus => BinaryOperationKind.Add,
                        BinaryOperatorType.Minus => BinaryOperationKind.Subtract,
                        BinaryOperatorType.Multiply => BinaryOperationKind.Multiply,
                        BinaryOperatorType.Divide => BinaryOperationKind.Divide,
                        BinaryOperatorType.EqualityCheck => BinaryOperationKind.Equal,
                        BinaryOperatorType.NegativeEqualityCheck => BinaryOperationKind.NotEqual,
                        BinaryOperatorType.Modulo => BinaryOperationKind.Modulo,
                        _ => throw new ArgumentOutOfRangeException()
                    };

                    _basicBlockStatements.Add(new Assign(
                        destination,
                        new BinaryOperation(leftOperand.ToOperand(), rightOperand.ToOperand(), binaryOperatorKind)));
                    break;
                }
        }

        return new PlaceResult(destination);
    }
}
