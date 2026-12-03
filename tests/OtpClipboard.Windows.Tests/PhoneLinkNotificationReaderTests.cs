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

    private sealed class NoOpStructureChangedHandler : IUIAutomationStructureChangedEventHandler
    {
        public void HandleStructureChangedEvent(IntPtr sender, UiaStructureChangeType changeType, IntPtr runtimeId) { }
    }
}
