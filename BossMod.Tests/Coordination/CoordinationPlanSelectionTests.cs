using System;
using System.IO;
using BossMod.Coordination;
using Xunit;

namespace BossMod.Tests.Coordination;

// SelectPlan is the only supported way to change which coordination plan an encounter executes;
// the multibox dropdown and the config-UI module popup both go through it, and the multibox
// auto-push keys off the ListModified it fires.
public class CoordinationPlanSelectionTests
{
    [Fact]
    public void SelectPlanSwitchesSelectionAndFiresListModifiedOnce()
    {
        WithDatabase(db =>
        {
            var (_, second) = AddTwoPlans(db);

            var fired = 0;
            using var sub = db.ListModified.Subscribe(_ => ++fired);

            Assert.True(db.SelectPlan(typeof(object), 1));
            Assert.Equal(1, fired);
            Assert.Same(second, db.GetPlans(typeof(object)).Plans[db.GetPlans(typeof(object)).SelectedIndex]);
        });
    }

    [Fact]
    public void SelectPlanPersistsSelectionToManifest()
    {
        WithDatabase((db, root) =>
        {
            AddTwoPlans(db);
            Assert.True(db.SelectPlan(typeof(object), 1));

            var manifest = File.ReadAllText(root + ".manifest.json");
            Assert.Contains("\"SelectedIndex\": 1", manifest, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void SelectPlanAcceptsMinusOneToDeselect()
    {
        WithDatabase(db =>
        {
            AddTwoPlans(db);
            Assert.True(db.SelectPlan(typeof(object), 1));

            Assert.True(db.SelectPlan(typeof(object), -1));
            Assert.Equal(-1, db.GetPlans(typeof(object)).SelectedIndex);
        });
    }

    [Fact]
    public void SelectPlanRejectsOutOfRangeIndexWithoutFiringOrChanging()
    {
        WithDatabase(db =>
        {
            AddTwoPlans(db);
            Assert.True(db.SelectPlan(typeof(object), 0));

            var fired = 0;
            using var sub = db.ListModified.Subscribe(_ => ++fired);

            Assert.False(db.SelectPlan(typeof(object), 2));
            Assert.False(db.SelectPlan(typeof(object), -2));
            Assert.Equal(0, fired);
            Assert.Equal(0, db.GetPlans(typeof(object)).SelectedIndex);
        });
    }

    [Fact]
    public void SelectPlanIsANoOpWhenIndexIsAlreadySelected()
    {
        WithDatabase(db =>
        {
            AddTwoPlans(db);
            Assert.True(db.SelectPlan(typeof(object), 1));

            var fired = 0;
            using var sub = db.ListModified.Subscribe(_ => ++fired);

            Assert.False(db.SelectPlan(typeof(object), 1));
            Assert.Equal(0, fired);
        });
    }

    [Fact]
    public void IsSelectedTracksTheSelectedInstanceNotAnEqualOne()
    {
        WithDatabase(db =>
        {
            var (first, second) = AddTwoPlans(db);
            Assert.True(db.SelectPlan(typeof(object), 0));

            Assert.True(db.IsSelected(first));
            Assert.False(db.IsSelected(second));

            // CoordinationPlan is a record, so a shallow copy shares every lane instance and
            // compares equal under '=='; the multibox push gate must not treat that as the
            // selected plan, or editing a copy would re-broadcast as if it were the live one
            var lookalike = first with { };
            Assert.Equal(first, lookalike);
            Assert.False(db.IsSelected(lookalike));
        });
    }

    [Fact]
    public void IsSelectedIsFalseWhenNothingIsSelected()
    {
        WithDatabase(db =>
        {
            var (first, _) = AddTwoPlans(db);
            Assert.True(db.SelectPlan(typeof(object), 0));
            Assert.True(db.SelectPlan(typeof(object), -1));
            Assert.False(db.IsSelected(first));
        });
    }

    private static (CoordinationPlan First, CoordinationPlan Second) AddTwoPlans(CoordinationPlanDatabase db)
    {
        var first = new CoordinationPlan("first", typeof(object)) { Guid = "p1" };
        var second = new CoordinationPlan("second", typeof(object)) { Guid = "p2" };
        db.ModifyPlan(null, first);
        db.ModifyPlan(null, second);
        return (first, second);
    }

    private static void WithDatabase(Action<CoordinationPlanDatabase> test)
        => WithDatabase((db, _) => test(db));

    private static void WithDatabase(Action<CoordinationPlanDatabase, string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), $"bmr-coord-{Guid.NewGuid()}");
        try
        {
            test(new CoordinationPlanDatabase(root), root);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
            var manifest = root + ".manifest.json";
            if (File.Exists(manifest))
                File.Delete(manifest);
        }
    }
}
