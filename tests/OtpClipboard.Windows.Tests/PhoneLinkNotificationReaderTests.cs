using OtpClipboard.Desktop;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public class PhoneLinkNotificationReaderTests
{
    [Fact]
    public void TakeTopCardLabelsBoundsToTopFiveAndSkipsBlanks()
    {
        string?[] labels =
        [
            "Messages A  Code 111111",
            "   ",
            null,
            "Messages B  Code 222222",
            "Messages C  Code 333333",
            "Messages D  Code 444444",
            "Messages E  Code 555555",
            "Messages F  Code 666666",
            "Messages G  Code 777777",
        ];

        var top = PhoneLinkNotificationReader.TakeTopCardLabels(labels);
        Assert.Equal(5, top.Count);
        Assert.Equal("Messages A  Code 111111", top[0]);
        Assert.Equal("Messages E  Code 555555", top[4]);
    }

    [Fact]
    public void BuildCardLabelPrefersCardNameAndFallsBackToChildTexts()
    {
        Assert.Equal(
            "Messages Bank  Code 123456",
            PhoneLinkNotificationReader.BuildCardLabel("  Messages Bank  Code 123456  ", ["Ignored"]));

        Assert.Equal(
            "Messages  Bank  Your code is 654321",
            PhoneLinkNotificationReader.BuildCardLabel("  ", ["Messages", null, " ", "Bank", "Your code is 654321"]));

        Assert.Null(PhoneLinkNotificationReader.BuildCardLabel(null, [" ", null]));
    }

    [Fact]
    public void CacheInvalidatesWhenPidOrWindowHandleChanges()
    {
        var hwnd1 = new IntPtr(0x1001);
        var hwnd2 = new IntPtr(0x2002);

        Assert.False(PhoneLinkNotificationReader.ShouldInvalidateCache(42, hwnd1, 42, hwnd1));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(42, hwnd1, 99, hwnd1));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(42, hwnd1, 42, hwnd2));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(0, hwnd1, 42, hwnd1));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(42, IntPtr.Zero, 42, hwnd1));
    }

    [Fact]
    public void IdentifiesNotificationCardsAndRelevantStructureChanges()
    {
        Assert.True(PhoneLinkNotificationReader.IsNotificationCard(
            UiaControlTypeIds.ListItem, PhoneLinkNotificationReader.CardClassName, string.Empty));
        Assert.True(PhoneLinkNotificationReader.IsNotificationCard(
            UiaControlTypeIds.ListItem, "ListViewItem", "NotificationCard_1"));
        Assert.False(PhoneLinkNotificationReader.IsNotificationCard(
            UiaControlTypeIds.Button, "Button", "DismissButton"));

        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(UiaStructureChangeType.ChildAdded));
        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(UiaStructureChangeType.ChildrenBulkAdded));
        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(UiaStructureChangeType.ChildrenInvalidated));
        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(UiaStructureChangeType.ChildrenReordered));
        Assert.False(PhoneLinkNotificationReader.IsRelevantStructureChange(UiaStructureChangeType.ChildRemoved));
        Assert.False(PhoneLinkNotificationReader.IsRelevantStructureChange(UiaStructureChangeType.ChildrenBulkRemoved));
    }

    [Fact]
    public void Uia3ComVtableBindingsWorkAgainstLiveWindow()
    {
        Exception? failure = null;
        var sta = new Thread(() =>
        {
            try
            {
                using var hostWindow = new DesktopHostWindow();
                var uia = Uia3.Create();
                IUIAutomationElement? element = null;
                IUIAutomationCacheRequest? cache = null;
                IUIAutomationCondition? cond1 = null;
                IUIAutomationCondition? cond2 = null;
                IUIAutomationCondition? orCond = null;
                IUIAutomationCondition? andCond = null;
                IUIAutomationTreeWalker? walker = null;
                IUIAutomationElement? updated = null;
                IUIAutomationElementArray? found = null;
                try
                {
                    element = uia.ElementFromHandle(hostWindow.Handle);
                    Assert.NotNull(element);
                    Assert.Equal(Environment.ProcessId, element.CurrentProcessId);
                    _ = element.CurrentAutomationId;

                    cache = uia.CreateCacheRequest();
                    cache.AutomationElementMode = UiaAutomationElementMode.Full;
                    cache.TreeScope = UiaTreeScope.Element | UiaTreeScope.Children;
                    cache.AddProperty(UiaPropertyIds.AutomationId);
                    cache.AddProperty(UiaPropertyIds.Name);
                    cache.AddProperty(UiaPropertyIds.ControlType);
                    cache.AddProperty(UiaPropertyIds.ClassName);

                    updated = element.BuildUpdatedCache(cache);
                    Assert.NotNull(updated);
                    Assert.NotEqual(0, updated.CachedControlType);
                    _ = updated.CachedName;
                    _ = updated.CachedAutomationId;
                    Assert.False(string.IsNullOrEmpty(updated.CachedClassName));

                    cond1 = uia.CreatePropertyCondition(UiaPropertyIds.AutomationId, PhoneLinkNotificationReader.NotificationsListAutomationId);
                    cond2 = uia.CreatePropertyCondition(UiaPropertyIds.ClassName, PhoneLinkNotificationReader.CardClassName);
                    orCond = uia.CreateOrCondition(cond1, cond2);
                    andCond = uia.CreateAndCondition(cond1, cond2);

                    Assert.Null(element.FindFirst(UiaTreeScope.Descendants, orCond));
                    found = element.FindAllBuildCache(UiaTreeScope.Descendants, andCond, cache);
                    Assert.NotNull(found);
                    Assert.Equal(0, found.Length);

                    walker = uia.ControlViewWalker;
                    Assert.NotNull(walker);
                    Assert.Null(walker.GetFirstChildElementBuildCache(element, cache));

                    var handler = new NoOpStructureChangedHandler();
                    uia.AddStructureChangedEventHandler(element, UiaTreeScope.Subtree, null, handler);
                    uia.RemoveStructureChangedEventHandler(element, handler);
                }
                finally
                {
                    Uia3.Release(found);
                    Uia3.Release(updated);
                    Uia3.Release(walker);
                    Uia3.Release(andCond);
                    Uia3.Release(orCond);
                    Uia3.Release(cond2);
                    Uia3.Release(cond1);
                    Uia3.Release(cache);
                    Uia3.Release(element);
                    Uia3.Release(uia);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(TimeSpan.FromSeconds(10)));
        if (failure is not null) throw failure;
    }

    [Fact]
    public void ListConditionsAreCachedPerUiaInstanceAndStoppedAfterDispose()
    {
        var fakeUia = new FakeUiaAutomation();
        using (var reader = new PhoneLinkNotificationReader(() => fakeUia))
        {
            var first = reader.GetOrCreateListConditions();
            var second = reader.GetOrCreateListConditions();

            Assert.NotNull(first);
            Assert.Same(first, second);
            Assert.Same(first.ListCondition, second!.ListCondition);
            Assert.Same(first.ScrollHostCondition, second.ScrollHostCondition);
            Assert.Same(first.ListOrHostCondition, second.ListOrHostCondition);
            Assert.Equal(2, fakeUia.CreatePropertyConditionCalls);
            Assert.Equal(1, fakeUia.CreateOrConditionCalls);
            Assert.Equal(
                [PhoneLinkNotificationReader.NotificationsListAutomationId, PhoneLinkNotificationReader.NotificationsListScrollHostAutomationId],
                fakeUia.PropertyValues);

            reader.Dispose();
            Assert.Null(reader.GetOrCreateListConditions());
            Assert.Equal(2, fakeUia.CreatePropertyConditionCalls);
            Assert.Equal(1, fakeUia.CreateOrConditionCalls);
        }
    }

    [Fact]
    public void LiveComListConditionsAreReusedAcrossCallsAndDisposedCleanly()
    {
        using var reader = new PhoneLinkNotificationReader();
        var first = reader.GetOrCreateListConditions();
        var second = reader.GetOrCreateListConditions();

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Same(first.ListCondition, second!.ListCondition);
        Assert.Same(first.ScrollHostCondition, second.ScrollHostCondition);
        Assert.Same(first.ListOrHostCondition, second.ListOrHostCondition);

        reader.Dispose();
        Assert.Null(reader.GetOrCreateListConditions());
    }

    private sealed class NoOpStructureChangedHandler : IUIAutomationStructureChangedEventHandler
    {
        public void HandleStructureChangedEvent(IntPtr sender, UiaStructureChangeType changeType, IntPtr runtimeId) { }
    }

    private sealed class FakeCondition : IUIAutomationCondition { }

    private sealed class FakeUiaAutomation : IUIAutomation
    {
        public int CreatePropertyConditionCalls { get; private set; }
        public int CreateOrConditionCalls { get; private set; }
        public List<object> PropertyValues { get; } = [];

        public IUIAutomationCondition CreatePropertyCondition(int propertyId, object value)
        {
            CreatePropertyConditionCalls++;
            PropertyValues.Add(value);
            return new FakeCondition();
        }

        public IUIAutomationCondition CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2)
        {
            CreateOrConditionCalls++;
            return new FakeCondition();
        }

        public void Slot03_CompareElements() => throw new NotSupportedException();
        public void Slot04_CompareRuntimeIds() => throw new NotSupportedException();
        public void Slot05_GetRootElement() => throw new NotSupportedException();
        public IUIAutomationElement? ElementFromHandle(IntPtr hwnd) => null;
        public void Slot07_ElementFromPoint() => throw new NotSupportedException();
        public void Slot08_GetFocusedElement() => throw new NotSupportedException();
        public void Slot09_GetRootElementBuildCache() => throw new NotSupportedException();
        public void Slot10_ElementFromHandleBuildCache() => throw new NotSupportedException();
        public void Slot11_ElementFromPointBuildCache() => throw new NotSupportedException();
        public void Slot12_GetFocusedElementBuildCache() => throw new NotSupportedException();
        public void Slot13_CreateTreeWalker() => throw new NotSupportedException();
        public IUIAutomationTreeWalker ControlViewWalker => throw new NotSupportedException();
        public void Slot15_ContentViewWalker() => throw new NotSupportedException();
        public void Slot16_RawViewWalker() => throw new NotSupportedException();
        public void Slot17_RawViewCondition() => throw new NotSupportedException();
        public void Slot18_ControlViewCondition() => throw new NotSupportedException();
        public void Slot19_ContentViewCondition() => throw new NotSupportedException();
        public IUIAutomationCacheRequest CreateCacheRequest() => throw new NotSupportedException();
        public void Slot21_CreateTrueCondition() => throw new NotSupportedException();
        public void Slot22_CreateFalseCondition() => throw new NotSupportedException();
        public void Slot24_CreatePropertyConditionEx() => throw new NotSupportedException();
        public IUIAutomationCondition CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2) => new FakeCondition();
        public void Slot26_CreateAndConditionFromArray() => throw new NotSupportedException();
        public void Slot27_CreateAndConditionFromNativeArray() => throw new NotSupportedException();
        public void Slot29_CreateOrConditionFromArray() => throw new NotSupportedException();
        public void Slot30_CreateOrConditionFromNativeArray() => throw new NotSupportedException();
        public void Slot31_CreateNotCondition() => throw new NotSupportedException();
        public void Slot32_AddAutomationEventHandler() => throw new NotSupportedException();
        public void Slot33_RemoveAutomationEventHandler() => throw new NotSupportedException();
        public void Slot34_AddPropertyChangedEventHandlerNativeArray() => throw new NotSupportedException();
        public void Slot35_AddPropertyChangedEventHandler() => throw new NotSupportedException();
        public void Slot36_RemovePropertyChangedEventHandler() => throw new NotSupportedException();
        public void AddStructureChangedEventHandler(IUIAutomationElement element, UiaTreeScope scope, IUIAutomationCacheRequest? cacheRequest, IUIAutomationStructureChangedEventHandler handler) { }
        public void RemoveStructureChangedEventHandler(IUIAutomationElement element, IUIAutomationStructureChangedEventHandler handler) { }
    }
}
