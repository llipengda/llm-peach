using System;
using NUnit.Framework;
using Peach.Core.Dom;
using Peach.LLM.Core;
using Peach.LLM.Core.Mutators;
using DomArray = Peach.Core.Dom.Array;
using Optional = Peach.LLM.Core.Dom.Optional;

namespace Peach.LLM.Test.Mutators;

[TestFixture]
public class FindTests
{
    private sealed class LookupMutator(DataElement obj) : LLMMutator(obj) { }

    private sealed class CallbackMutator(DataElement obj) : LLMMutator(obj)
    {
        public Action<DataElement> Callback;
        protected override void PerformMutation(DataElement obj) => Callback(obj);
    }

    private sealed class ContentLookupAddMutator(DataElement obj) : LLMAddMutator(obj)
    {
        public DataElement Resolved;
        protected override void InitializeAddedContent(DataElement content) =>
            Resolved = Find("Root.extra.value");
    }

    [Test]
    public void StructuralInitializerCanUseAutomaticBindingForAbsentContent()
    {
        var root = new DataModel("Root");
        var optional = new Optional("extra");
        var value = new Number("value");
        root.Add(optional);
        optional.Add(value);
        optional.Exists = false;
        var mutator = new ContentLookupAddMutator(new Number("oldTarget"));
        mutator.randomMutation(optional);
        Assert.That(mutator.Resolved, Is.SameAs(value));
        Assert.That(optional.Exists, Is.True);
        Assert.Throws<InvalidOperationException>(() => mutator.Find("Root"));
    }

    [Test]
    public void AutomaticBindingUsesEachCurrentIterationAndIsClearedAfterwards()
    {
        var tree = Rows();
        var other = Rows();
        var mutator = new CallbackMutator(new Number("oldTarget"));
        mutator.Callback = obj =>
        {
            Assert.That(mutator.Find("Root.items[].value"), Is.SameAs(obj));
            Assert.That(mutator.Find("../value"), Is.SameAs(obj));
        };
        Assert.Throws<InvalidOperationException>(() => mutator.Find("Root.items[].value"));
        mutator.randomMutation(tree.First);
        mutator.randomMutation(tree.Second);
        mutator.randomMutation(other.Second);
        Assert.Throws<InvalidOperationException>(() => mutator.Find("Root.items[].value"));
    }

    [Test]
    public void AutomaticBindingIsClearedWhenMutationThrows()
    {
        var tree = Rows();
        var mutator = new CallbackMutator(tree.First);
        mutator.Callback = obj => throw new ApplicationException("mutation failed");
        Assert.Throws<ApplicationException>(() => mutator.randomMutation(tree.Second));
        Assert.Throws<InvalidOperationException>(() => mutator.Find("Root.items[].value"));
        mutator.Callback = obj => Assert.That(mutator.Find("Root.items[].value"), Is.SameAs(tree.First));
        mutator.randomMutation(tree.First);
    }

    [Test]
    public void NestedMutationRestoresOuterBindingEvenWhenInnerMutationThrows()
    {
        var tree = Rows();
        var mutator = new CallbackMutator(tree.Root);
        mutator.Callback = obj =>
        {
            Assert.That(mutator.Find("Root.items[].value"), Is.SameAs(obj));
            if (ReferenceEquals(obj, tree.First))
                throw new ApplicationException("inner mutation failed");
            Assert.Throws<ApplicationException>(() => mutator.randomMutation(tree.First));
            Assert.That(mutator.Find("Root.items[].value"), Is.SameAs(tree.Second));
        };
        mutator.randomMutation(tree.Second);
        Assert.Throws<InvalidOperationException>(() => mutator.Find("Root"));
    }

    private static (DataModel Root, DomArray Items, Number First, Number Second) Rows()
    {
        var root = new DataModel("Root");
        var items = new DomArray("items") { OriginalElement = new Block("items") };
        root.Add(items);
        var first = new Number("value");
        var second = new Number("value");
        var row0 = new Block("items_0");
        var row1 = new Block("items_1");
        row0.Add(first);
        row1.Add(second);
        items.Add(row0);
        items.Add(row1);
        return (root, items, first, second);
    }

    [Test]
    public void FindsRootAndSiblingUsingCurrentIterationObject()
    {
        var original = TestSupport.ParseModel("<Number name='value' size='8'/><Number name='other' size='8'/>");
        var current = TestSupport.ParseModel("<Number name='value' size='8'/><Number name='other' size='8'/>");
        var mutator = new LookupMutator(original[0]);
        Assert.That(mutator.Find(current[0], "Root"), Is.SameAs(current));
        Assert.That(mutator.Find(current[0], "Root.other"), Is.SameAs(current[1]));
        Assert.That(mutator.Find(current[0], "other"), Is.Null);
        Assert.That(mutator.Find(current[0], "root.other"), Is.Null);
        Assert.That(mutator.Find(current[0], "Root.missing"), Is.Null);
    }

    [Test]
    public void WildcardUsesCurrentItemAndConcretePathCanSelectAnother()
    {
        var tree = Rows();
        var mutator = new LookupMutator(tree.Second);
        Assert.That(mutator.Find(tree.Second, "Root.items[].value"), Is.SameAs(tree.Second));
        Assert.That(mutator.Find(tree.Second, "Root.items[]"), Is.SameAs(tree.Second.parent));
        Assert.That(mutator.Find(tree.Second, "Root.items"), Is.SameAs(tree.Items));
        Assert.That(mutator.Find(tree.Second, "Root.items.items_0.value"), Is.SameAs(tree.First));

        tree.Second.parent.Remove(tree.Second);
        Assert.That(mutator.Find(tree.Items[1], "Root.items[].value"), Is.Null);
    }

    [Test]
    public void UnboundWildcardRequiresUniqueMatch()
    {
        var tree = Rows();
        var mutator = new LookupMutator(tree.Root);
        Assert.Throws<InvalidOperationException>(() => mutator.Find(tree.Root, "Root.items[].value"));
        tree.Items.RemoveAt(1);
        Assert.That(mutator.Find(tree.Root, "Root.items[].value"), Is.SameAs(tree.First));
        tree.Items.RemoveAt(0);
        Assert.That(mutator.Find(tree.Root, "Root.items[].value"), Is.Null);
        Assert.That(mutator.Find(tree.Root, "Root.items.items"), Is.Null);
    }

    [Test]
    public void BindsNestedArraysAndDoesNotReuseIndexAcrossDifferentArrays()
    {
        var tree = Rows();
        var cells = new DomArray("cells") { OriginalElement = new Number("cells") };
        ((Block)tree.Second.parent).Add(cells);
        cells.Add(new Number("cells_0"));
        var cell = new Number("cells_3");
        cells.Add(cell);
        var others = new DomArray("others") { OriginalElement = new Number("others") };
        ((Block)tree.Second.parent).Add(others);
        others.Add(new Number("others_0"));
        others.Add(new Number("others_3"));

        var mutator = new LookupMutator(cell);
        Assert.That(mutator.Find(cell, "Root.items[].cells[]"), Is.SameAs(cell));
        Assert.That(mutator.Find(cell, "Root.items[].value"), Is.SameAs(tree.Second));
        Assert.Throws<InvalidOperationException>(() => mutator.Find(cell, "Root.items[].others[]"));
    }

    [Test]
    public void RelativePathsResolveChildrenSiblingsAndAncestors()
    {
        var root = TestSupport.ParseModel("<Block name='body'><Number name='flag' size='8'/>" +
                                         "<Block name='client'><String name='text'/></Block></Block>");
        var body = (Block)root[0];
        var client = (Block)body[1];
        var text = client[0];
        var mutator = new LookupMutator(root);
        Assert.That(mutator.Find(client, "./text"), Is.SameAs(text));
        Assert.That(mutator.Find(client, "../flag"), Is.SameAs(body[0]));
        Assert.That(mutator.Find(text, "../../flag"), Is.SameAs(body[0]));
        Assert.That(mutator.Find(text, "../../../body.flag"), Is.SameAs(body[0]));
        Assert.That(mutator.Find(client, "./../flag"), Is.SameAs(body[0]));
        Assert.That(mutator.Find(client, "./missing"), Is.Null);
        Assert.That(mutator.Find(client, "text"), Is.Null);
    }

    [TestCase(".", 0)]
    [TestCase("./", 0)]
    [TestCase("..", 1)]
    [TestCase("../", 1)]
    [TestCase("../..", 2)]
    [TestCase("../../", 2)]
    [TestCase("../../..", 3)]
    public void RelativePathsCanReturnOriginOrAncestor(string path, int levels)
    {
        var tree = Rows();
        DataElement expected = tree.Second;
        for (var i = 0; i < levels; ++i)
            expected = expected.parent;
        Assert.That(new LookupMutator(tree.Root).Find(tree.Second, path), Is.SameAs(expected));
    }

    [Test]
    public void RelativePathsAboveRootReturnNull()
    {
        var tree = Rows();
        var mutator = new LookupMutator(tree.Root);
        Assert.That(mutator.Find(tree.Root, ".."), Is.Null);
        Assert.That(mutator.Find(tree.Second, "../../../../items[]"), Is.Null);
    }

    [Test]
    public void RelativeArrayPathsKeepOriginContextAndAmbiguityRules()
    {
        var tree = Rows();
        var mutator = new LookupMutator(tree.Root);
        Assert.That(mutator.Find(tree.Second, "../../../items[].value"), Is.SameAs(tree.Second));
        Assert.That(mutator.Find(tree.Second, "../../items_0.value"), Is.SameAs(tree.First));
        Assert.Throws<InvalidOperationException>(() => mutator.Find(tree.Root, "./items[].value"));
    }

    [Test]
    public void CanInitializeAbsentOptionalContentWithoutActivatingIt()
    {
        var root = new DataModel("Root");
        var optional = new Optional("extra");
        var value = new Number("value");
        root.Add(optional);
        optional.Add(value);
        optional.Exists = false;

        Assert.That(new LookupMutator(root).Find(root, "Root.extra.value"), Is.SameAs(value));
        Assert.That(new LookupMutator(root).Find(optional, "./value"), Is.SameAs(value));
        Assert.That(optional.Exists, Is.False);
        Assert.That(value.MatchesPath("Root.extra.value"), Is.False);
    }

    [Test]
    public void SearchesOnlySelectedChoiceBranch()
    {
        var root = TestSupport.ParseModel("<Choice name='choice'><Number name='a' size='8'/>" +
                                         "<Number name='b' size='8'/></Choice>");
        var choice = (Choice)root[0];
        choice.SelectElement(choice.choiceElements["b"]);
        var mutator = new LookupMutator(root);
        Assert.That(mutator.Find(root, "Root.choice.a"), Is.Null);
        Assert.That(mutator.Find(root, "Root.choice.b"), Is.SameAs(choice.SelectedElement));
    }

    [Test]
    public void PathNamesAreLiteralAndCaseSensitive()
    {
        var root = new DataModel("根");
        var child = new Number("字段+$");
        root.Add(child);
        Assert.That(new LookupMutator(root).Find(root, "根.字段+$"), Is.SameAs(child));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(".Root")]
    [TestCase("Root.")]
    [TestCase("Root..value")]
    [TestCase("Root.items[0].value")]
    [TestCase("Root.items[][]")]
    [TestCase("Root[].value")]
    [TestCase("Root/value")]
    [TestCase("Root\\value")]
    [TestCase(".//value")]
    [TestCase("..//value")]
    [TestCase("./items[0]")]
    [TestCase("./value/../other")]
    [TestCase("../value.")]
    public void InvalidPathsFailExplicitly(string path)
    {
        var root = new DataModel("Root");
        Assert.Throws<ArgumentException>(() => new LookupMutator(root).Find(root, path));
    }

    [Test]
    public void NullOriginFailsExplicitly()
    {
        Assert.Throws<ArgumentNullException>(() => new LookupMutator(new Number("value")).Find(null, "Root"));
    }
}
