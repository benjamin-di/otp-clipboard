using System.Runtime.InteropServices;

namespace OtpClipboard.Desktop;

/// <summary>
/// Minimal native COM UI Automation 3 (CUIAutomation8) interop.
/// Replaces Microsoft.WindowsDesktop.App.WPF (System.Windows.Automation) with direct
/// vtable bindings verified against UIAutomationCore.dll.
/// </summary>
internal static class Uia3
{
    internal static IUIAutomation Create() => (IUIAutomation)(object)new CUIAutomation8();

    internal static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try { Marshal.ReleaseComObject(comObject); }
            catch { }
        }
    }
}

internal static class UiaPropertyIds
{
    internal const int ProcessId = 30002;
    internal const int ControlType = 30003;
    internal const int Name = 30005;
    internal const int AutomationId = 30011;
    internal const int ClassName = 30012;
}

internal static class UiaControlTypeIds
{
    internal const int Button = 50000;
    internal const int ListItem = 50007;
    internal const int Text = 50020;
}

[Flags]
internal enum UiaTreeScope
{
    None = 0,
    Element = 1,
    Children = 2,
    Descendants = 4,
    Parent = 8,
    Ancestors = 16,
    Subtree = Element | Children | Descendants,
}

internal enum UiaAutomationElementMode
{
    None = 0,
    Full = 1,
}

internal enum UiaStructureChangeType
{
    ChildAdded = 0,
    ChildRemoved = 1,
    ChildrenInvalidated = 2,
    ChildrenBulkAdded = 3,
    ChildrenBulkRemoved = 4,
    ChildrenReordered = 5,
}

[ComImport]
[Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
internal class CUIAutomation8
{
}

[ComImport]
[Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationCondition
{
}

[ComImport]
[Guid("14314595-B4BC-4055-95F2-58F2E42C9855")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElementArray
{
    int Length { get; }
    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElement GetElement(int index);
}

[ComImport]
[Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationCacheRequest
{
    void AddProperty(int propertyId);
    void AddPattern(int patternId);
    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationCacheRequest Clone();
    UiaTreeScope TreeScope { get; set; }
    IUIAutomationCondition TreeFilter { [return: MarshalAs(UnmanagedType.Interface)] get; [param: MarshalAs(UnmanagedType.Interface)] set; }
    UiaAutomationElementMode AutomationElementMode { get; set; }
}

[ComImport]
[Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTreeWalker
{
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetParentElement([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetFirstChildElement([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetLastChildElement([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetNextSiblingElement([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetPreviousSiblingElement([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? NormalizeElement([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetParentElementBuildCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetFirstChildElementBuildCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetLastChildElementBuildCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetNextSiblingElementBuildCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? GetPreviousSiblingElementBuildCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);
    [return: MarshalAs(UnmanagedType.Interface)] IUIAutomationElement? NormalizeElementBuildCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);
    IUIAutomationCondition Condition { [return: MarshalAs(UnmanagedType.Interface)] get; }
}

[ComImport]
[Guid("E81D1B4E-11C5-42F8-9754-E7036C79F054")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationStructureChangedEventHandler
{
    void HandleStructureChangedEvent(IntPtr sender, UiaStructureChangeType changeType, IntPtr runtimeId);
}

[ComImport]
[Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    void Slot03_SetFocus();
    void Slot04_GetRuntimeId();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElement? FindFirst(UiaTreeScope scope, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition);

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElementArray? FindAll(UiaTreeScope scope, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition);

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElement? FindFirstBuildCache(UiaTreeScope scope, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElementArray? FindAllBuildCache(UiaTreeScope scope, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElement BuildUpdatedCache([MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest cacheRequest);

    void Slot10_GetCurrentPropertyValue();
    void Slot11_GetCurrentPropertyValueEx();
    void Slot12_GetCachedPropertyValue();
    void Slot13_GetCachedPropertyValueEx();
    void Slot14_GetCurrentPatternAs();
    void Slot15_GetCachedPatternAs();
    void Slot16_GetCurrentPattern();
    void Slot17_GetCachedPattern();
    void Slot18_GetCachedParent();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElementArray? GetCachedChildren();

    int CurrentProcessId { get; }

    void Slot21_CurrentControlType();
    void Slot22_CurrentLocalizedControlType();
    void Slot23_CurrentName();
    void Slot24_CurrentAcceleratorKey();
    void Slot25_CurrentAccessKey();
    void Slot26_CurrentHasKeyboardFocus();
    void Slot27_CurrentIsKeyboardFocusable();
    void Slot28_CurrentIsEnabled();

    string? CurrentAutomationId { [return: MarshalAs(UnmanagedType.BStr)] get; }

    void Slot30_CurrentClassName();
    void Slot31_CurrentHelpText();
    void Slot32_CurrentCulture();
    void Slot33_CurrentIsControlElement();
    void Slot34_CurrentIsContentElement();
    void Slot35_CurrentIsPassword();
    void Slot36_CurrentNativeWindowHandle();
    void Slot37_CurrentItemType();
    void Slot38_CurrentIsOffscreen();
    void Slot39_CurrentOrientation();
    void Slot40_CurrentFrameworkId();
    void Slot41_CurrentIsRequiredForForm();
    void Slot42_CurrentItemStatus();
    void Slot43_CurrentBoundingRectangle();
    void Slot44_CurrentLabeledBy();
    void Slot45_CurrentAriaRole();
    void Slot46_CurrentAriaProperties();
    void Slot47_CurrentIsDataValidForForm();
    void Slot48_CurrentControllerFor();
    void Slot49_CurrentDescribedBy();
    void Slot50_CurrentFlowsTo();
    void Slot51_CurrentProviderDescription();
    void Slot52_CachedProcessId();

    int CachedControlType { get; }

    void Slot54_CachedLocalizedControlType();

    string? CachedName { [return: MarshalAs(UnmanagedType.BStr)] get; }

    void Slot56_CachedAcceleratorKey();
    void Slot57_CachedAccessKey();
    void Slot58_CachedHasKeyboardFocus();
    void Slot59_CachedIsKeyboardFocusable();
    void Slot60_CachedIsEnabled();

    string? CachedAutomationId { [return: MarshalAs(UnmanagedType.BStr)] get; }
    string? CachedClassName { [return: MarshalAs(UnmanagedType.BStr)] get; }
}

[ComImport]
[Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    void Slot03_CompareElements();
    void Slot04_CompareRuntimeIds();
    void Slot05_GetRootElement();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationElement? ElementFromHandle(IntPtr hwnd);

    void Slot07_ElementFromPoint();
    void Slot08_GetFocusedElement();
    void Slot09_GetRootElementBuildCache();
    void Slot10_ElementFromHandleBuildCache();
    void Slot11_ElementFromPointBuildCache();
    void Slot12_GetFocusedElementBuildCache();
    void Slot13_CreateTreeWalker();

    IUIAutomationTreeWalker ControlViewWalker { [return: MarshalAs(UnmanagedType.Interface)] get; }

    void Slot15_ContentViewWalker();
    void Slot16_RawViewWalker();
    void Slot17_RawViewCondition();
    void Slot18_ControlViewCondition();
    void Slot19_ContentViewCondition();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationCacheRequest CreateCacheRequest();

    void Slot21_CreateTrueCondition();
    void Slot22_CreateFalseCondition();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);

    void Slot24_CreatePropertyConditionEx();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationCondition CreateAndCondition(
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition1,
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition2);

    void Slot26_CreateAndConditionFromArray();
    void Slot27_CreateAndConditionFromNativeArray();

    [return: MarshalAs(UnmanagedType.Interface)]
    IUIAutomationCondition CreateOrCondition(
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition1,
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition2);

    void Slot29_CreateOrConditionFromArray();
    void Slot30_CreateOrConditionFromNativeArray();
    void Slot31_CreateNotCondition();
    void Slot32_AddAutomationEventHandler();
    void Slot33_RemoveAutomationEventHandler();
    void Slot34_AddPropertyChangedEventHandlerNativeArray();
    void Slot35_AddPropertyChangedEventHandler();
    void Slot36_RemovePropertyChangedEventHandler();

    void AddStructureChangedEventHandler(
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element,
        UiaTreeScope scope,
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationCacheRequest? cacheRequest,
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationStructureChangedEventHandler handler);

    void RemoveStructureChangedEventHandler(
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationElement element,
        [MarshalAs(UnmanagedType.Interface)] IUIAutomationStructureChangedEventHandler handler);
}
