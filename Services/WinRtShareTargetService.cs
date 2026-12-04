using System.Runtime.InteropServices;

namespace Clip2PC.Services;

public sealed record ShareActivationPayload(
    IReadOnlyList<string> FilePaths,
    string? Text);

/// <summary>
/// Extracts Windows 11 Share Sheet activation data (StorageItems and Text)
/// using native WinRT COM ABI interop without requiring extra SDK packs.
/// </summary>
public static class WinRtShareTargetService
{
    private const int ActivationKindShareTarget = 2;
    private const int AsyncStatusCompleted = 1;
    private const int AsyncStatusCanceled = 2;
    private const int AsyncStatusError = 3;

    private static Guid IidAppInstanceStatics = new("9d11e77f-9ea6-47af-a6ec-46784c5ba254");
    private static Guid IidActivatedEventArgs = new("cf651713-cd08-4fd8-b697-a281b6544e2e");
    private static Guid IidShareTargetActivatedEventArgs = new("4bdaf9c8-cdb2-4acb-bfc3-6648563378ec");
    private static Guid IidStandardDataFormatsStatics = new("7ed681a1-a880-40c9-b4ed-0bee1e15f549");
    private static Guid IidAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static Guid IidStorageItem = new("4207a996-ca2f-42f7-bde8-8b10457a7f30");

    public static async Task<ShareActivationPayload?> TryExtractShareTargetAsync()
    {
        IntPtr appInstanceStatics = IntPtr.Zero;
        IntPtr activatedArgs = IntPtr.Zero;
        IntPtr shareTargetArgs = IntPtr.Zero;
        IntPtr shareOperation = IntPtr.Zero;
        IntPtr dataPackageView = IntPtr.Zero;
        IntPtr stdFormatsStatics = IntPtr.Zero;

        try
        {
            if (GetActivationFactory("Windows.ApplicationModel.AppInstance", ref IidAppInstanceStatics, out appInstanceStatics) < 0 ||
                appInstanceStatics == IntPtr.Zero)
            {
                return null;
            }

            // IAppInstanceStatics slot 7: GetActivatedEventArgs(out IActivatedEventArgs)
            var getActivatedArgs = GetVTableDelegate<GetPtrOutDelegate>(appInstanceStatics, 7);
            if (getActivatedArgs(appInstanceStatics, out activatedArgs) < 0 || activatedArgs == IntPtr.Zero)
                return null;

            if (Marshal.QueryInterface(activatedArgs, ref IidActivatedEventArgs, out IntPtr baseArgs) < 0 || baseArgs == IntPtr.Zero)
                return null;

            int kind;
            try
            {
                // IActivatedEventArgs slot 6: get_Kind(out ActivationKind)
                var getKind = GetVTableDelegate<GetIntOutDelegate>(baseArgs, 6);
                if (getKind(baseArgs, out kind) < 0 || kind != ActivationKindShareTarget)
                    return null;
            }
            finally
            {
                Marshal.Release(baseArgs);
            }

            if (Marshal.QueryInterface(activatedArgs, ref IidShareTargetActivatedEventArgs, out shareTargetArgs) < 0 ||
                shareTargetArgs == IntPtr.Zero)
            {
                return null;
            }

            // IShareTargetActivatedEventArgs slot 6: get_ShareOperation(out ShareOperation)
            var getShareOp = GetVTableDelegate<GetPtrOutDelegate>(shareTargetArgs, 6);
            if (getShareOp(shareTargetArgs, out shareOperation) < 0 || shareOperation == IntPtr.Zero)
                return null;

            // IShareOperation slot 9: ReportStarted()
            GetVTableDelegate<ActionHrDelegate>(shareOperation, 9)(shareOperation);

            // IShareOperation slot 6: get_Data(out DataPackageView)
            var getData = GetVTableDelegate<GetPtrOutDelegate>(shareOperation, 6);
            if (getData(shareOperation, out dataPackageView) < 0 || dataPackageView == IntPtr.Zero)
                return null;

            if (GetActivationFactory("Windows.ApplicationModel.DataTransfer.StandardDataFormats", ref IidStandardDataFormatsStatics, out stdFormatsStatics) < 0 ||
                stdFormatsStatics == IntPtr.Zero)
            {
                return null;
            }

            var files = new List<string>();
            string? text = null;

            // Check StorageItems (slot 11 on IStandardDataFormatsStatics)
            IntPtr storageFormatHStr = IntPtr.Zero;
            try
            {
                if (GetVTableDelegate<GetPtrOutDelegate>(stdFormatsStatics, 11)(stdFormatsStatics, out storageFormatHStr) >= 0 &&
                    DataPackageContains(dataPackageView, storageFormatHStr))
                {
                    await ExtractStorageItemsAsync(dataPackageView, files);
                }
            }
            finally
            {
                DeleteHString(storageFormatHStr);
            }

            // Check Text (slot 6 on IStandardDataFormatsStatics)
            IntPtr textFormatHStr = IntPtr.Zero;
            try
            {
                if (GetVTableDelegate<GetPtrOutDelegate>(stdFormatsStatics, 6)(stdFormatsStatics, out textFormatHStr) >= 0 &&
                    DataPackageContains(dataPackageView, textFormatHStr))
                {
                    text = await ExtractTextAsync(dataPackageView);
                }
            }
            finally
            {
                DeleteHString(textFormatHStr);
            }

            // Fallback: check WebLink/Uri (slot 7) when no plain Text was provided
            if (string.IsNullOrEmpty(text) && files.Count == 0)
            {
                IntPtr uriFormatHStr = IntPtr.Zero;
                try
                {
                    if (GetVTableDelegate<GetPtrOutDelegate>(stdFormatsStatics, 7)(stdFormatsStatics, out uriFormatHStr) >= 0 &&
                        DataPackageContains(dataPackageView, uriFormatHStr))
                    {
                        text = await ExtractUriAsync(dataPackageView);
                    }
                }
                finally
                {
                    DeleteHString(uriFormatHStr);
                }
            }

            // IShareOperation slot 10: ReportDataRetrieved(), slot 12: ReportCompleted()
            GetVTableDelegate<ActionHrDelegate>(shareOperation, 10)(shareOperation);
            GetVTableDelegate<ActionHrDelegate>(shareOperation, 12)(shareOperation);

            if (files.Count == 0 && string.IsNullOrEmpty(text))
                return null;

            return new ShareActivationPayload(files, text);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseIfNonZero(stdFormatsStatics);
            ReleaseIfNonZero(dataPackageView);
            ReleaseIfNonZero(shareOperation);
            ReleaseIfNonZero(shareTargetArgs);
            ReleaseIfNonZero(activatedArgs);
            ReleaseIfNonZero(appInstanceStatics);
        }
    }

    private static bool DataPackageContains(IntPtr dataPackageView, IntPtr formatHString)
    {
        if (formatHString == IntPtr.Zero)
            return false;

        // IDataPackageView slot 10: Contains(HSTRING formatId, out boolean)
        var contains = GetVTableDelegate<ContainsDelegate>(dataPackageView, 10);
        return contains(dataPackageView, formatHString, out byte hasFormat) >= 0 && hasFormat != 0;
    }

    private static async Task ExtractStorageItemsAsync(IntPtr dataPackageView, List<string> targetPaths)
    {
        IntPtr asyncOp = IntPtr.Zero;
        IntPtr vectorView = IntPtr.Zero;

        try
        {
            // IDataPackageView slot 19: GetStorageItemsAsync(out IAsyncOperation<IVectorView<IStorageItem>>)
            if (GetVTableDelegate<GetPtrOutDelegate>(dataPackageView, 19)(dataPackageView, out asyncOp) < 0 ||
                asyncOp == IntPtr.Zero)
            {
                return;
            }

            if (!await WaitForAsyncOperationAsync(asyncOp))
                return;

            // IAsyncOperation<T> slot 8: GetResults(out T)
            if (GetVTableDelegate<GetPtrOutDelegate>(asyncOp, 8)(asyncOp, out vectorView) < 0 ||
                vectorView == IntPtr.Zero)
            {
                return;
            }

            // IVectorView<T> slot 7: get_Size(out uint)
            if (GetVTableDelegate<GetUIntOutDelegate>(vectorView, 7)(vectorView, out uint count) < 0)
                return;

            var getAt = GetVTableDelegate<GetAtDelegate>(vectorView, 6);
            for (uint i = 0; i < count; i++)
            {
                IntPtr itemPtr = IntPtr.Zero;
                IntPtr storageItem = IntPtr.Zero;
                IntPtr pathHStr = IntPtr.Zero;
                try
                {
                    if (getAt(vectorView, i, out itemPtr) < 0 || itemPtr == IntPtr.Zero)
                        continue;

                    if (Marshal.QueryInterface(itemPtr, ref IidStorageItem, out storageItem) < 0 ||
                        storageItem == IntPtr.Zero)
                    {
                        continue;
                    }

                    // IStorageItem slot 12: get_Path(out HSTRING)
                    if (GetVTableDelegate<GetPtrOutDelegate>(storageItem, 12)(storageItem, out pathHStr) >= 0)
                    {
                        string? path = HStringToManaged(pathHStr);
                        if (!string.IsNullOrWhiteSpace(path))
                            targetPaths.Add(path);
                    }
                }
                finally
                {
                    DeleteHString(pathHStr);
                    ReleaseIfNonZero(storageItem);
                    ReleaseIfNonZero(itemPtr);
                }
            }
        }
        finally
        {
            ReleaseIfNonZero(vectorView);
            ReleaseIfNonZero(asyncOp);
        }
    }

    private static async Task<string?> ExtractTextAsync(IntPtr dataPackageView)
    {
        IntPtr asyncOp = IntPtr.Zero;
        IntPtr hstr = IntPtr.Zero;

        try
        {
            // IDataPackageView slot 12: GetTextAsync(out IAsyncOperation<HSTRING>)
            if (GetVTableDelegate<GetPtrOutDelegate>(dataPackageView, 12)(dataPackageView, out asyncOp) < 0 ||
                asyncOp == IntPtr.Zero)
            {
                return null;
            }

            if (!await WaitForAsyncOperationAsync(asyncOp))
                return null;

            if (GetVTableDelegate<GetPtrOutDelegate>(asyncOp, 8)(asyncOp, out hstr) < 0)
                return null;

            return HStringToManaged(hstr);
        }
        finally
        {
            DeleteHString(hstr);
            ReleaseIfNonZero(asyncOp);
        }
    }

    private static async Task<string?> ExtractUriAsync(IntPtr dataPackageView)
    {
        IntPtr asyncOp = IntPtr.Zero;
        IntPtr uriObj = IntPtr.Zero;
        IntPtr rawUriHStr = IntPtr.Zero;

        try
        {
            // IDataPackageView slot 14: GetUriAsync(out IAsyncOperation<Uri>)
            if (GetVTableDelegate<GetPtrOutDelegate>(dataPackageView, 14)(dataPackageView, out asyncOp) < 0 ||
                asyncOp == IntPtr.Zero)
            {
                return null;
            }

            if (!await WaitForAsyncOperationAsync(asyncOp))
                return null;

            if (GetVTableDelegate<GetPtrOutDelegate>(asyncOp, 8)(asyncOp, out uriObj) < 0 ||
                uriObj == IntPtr.Zero)
            {
                return null;
            }

            // IUriRuntimeClass slot 16: get_RawUri(out HSTRING)
            if (GetVTableDelegate<GetPtrOutDelegate>(uriObj, 16)(uriObj, out rawUriHStr) < 0)
                return null;

            return HStringToManaged(rawUriHStr);
        }
        finally
        {
            DeleteHString(rawUriHStr);
            ReleaseIfNonZero(uriObj);
            ReleaseIfNonZero(asyncOp);
        }
    }

    private static async Task<bool> WaitForAsyncOperationAsync(IntPtr asyncOp)
    {
        if (Marshal.QueryInterface(asyncOp, ref IidAsyncInfo, out IntPtr asyncInfo) < 0 ||
            asyncInfo == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var getStatus = GetVTableDelegate<GetIntOutDelegate>(asyncInfo, 7);
            for (int i = 0; i < 400; i++) // up to ~6 seconds
            {
                if (getStatus(asyncInfo, out int status) < 0)
                    return false;

                if (status == AsyncStatusCompleted)
                    return true;
                if (status == AsyncStatusCanceled || status == AsyncStatusError)
                    return false;

                await Task.Delay(15);
            }
            return false;
        }
        finally
        {
            Marshal.Release(asyncInfo);
        }
    }

    private static int GetActivationFactory(string className, ref Guid iid, out IntPtr factory)
    {
        factory = IntPtr.Zero;
        if (WindowsCreateString(className, className.Length, out IntPtr hstr) < 0)
            return -1;

        try
        {
            return RoGetActivationFactory(hstr, ref iid, out factory);
        }
        finally
        {
            DeleteHString(hstr);
        }
    }

    private static string? HStringToManaged(IntPtr hstr)
    {
        if (hstr == IntPtr.Zero)
            return null;

        IntPtr buf = WindowsGetStringRawBuffer(hstr, out uint length);
        if (buf == IntPtr.Zero || length == 0)
            return string.Empty;

        return Marshal.PtrToStringUni(buf, (int)length);
    }

    private static void DeleteHString(IntPtr hstr)
    {
        if (hstr != IntPtr.Zero)
            WindowsDeleteString(hstr);
    }

    private static void ReleaseIfNonZero(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            Marshal.Release(ptr);
    }

    private static TDelegate GetVTableDelegate<TDelegate>(IntPtr comPtr, int slotIndex) where TDelegate : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comPtr);
        IntPtr methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ActionHrDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtrOutDelegate(IntPtr thisPtr, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntOutDelegate(IntPtr thisPtr, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUIntOutDelegate(IntPtr thisPtr, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ContainsDelegate(IntPtr thisPtr, IntPtr formatHStr, out byte result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAtDelegate(IntPtr thisPtr, uint index, out IntPtr item);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
