// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;

namespace COMRegistration
{
    // -------------------------------------------------------------------------
    // Minimal COM class factory for an out-of-proc LocalServer EXE.
    //
    // Why this exists:
    // - When a COM client (e.g., the RDP client) activates your CLSID, COM
    //   asks your EXE for an IClassFactory implementation so it can create objects.
    //
    // Key docs:
    // - IClassFactory (Win32): https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iclassfactory
    // - Implementing IClassFactory (overview): https://learn.microsoft.com/en-us/windows/win32/com/implementing-iclassfactory
    // -------------------------------------------------------------------------

    // COM interface definition for IClassFactory.
    // This is the classic COM class factory interface. COM calls CreateInstance()
    // to obtain an interface pointer on a newly created COM object.
    //
    // Docs:
    // - IClassFactory: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iclassfactory
    [ComImport]
    [ComVisible(false)] // We *consume* this interface; we don't want it exported as a managed-visible type.
    [Guid("00000001-0000-0000-C000-000000000046")] // IID_IClassFactory
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IClassFactory
    {
        // IClassFactory::CreateInstance
        //
        // Parameters:
        // - pUnkOuter: non-null only when the client requests COM aggregation.
        // - riid: the IID of the interface the client wants back.
        // - ppvObject: receives the interface pointer (IUnknown-derived) on success.
        //
        // Docs:
        // - CreateInstance: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iclassfactory-createinstance
        void CreateInstance(
            [MarshalAs(UnmanagedType.Interface)] object pUnkOuter,
            ref Guid riid,
            out IntPtr ppvObject);

        // IClassFactory::LockServer
        //
        // COM calls this to request the server stay loaded or allow unloading.
        // For small samples, it's common to ignore this; in production you may
        // maintain a lock count and prevent shutdown while locked.
        //
        // Docs:
        // - LockServer: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iclassfactory-lockserver
        void LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
    }

    // -------------------------------------------------------------------------
    // SimpleClassFactory<T>
    //
    // A generic, minimal class factory that constructs managed objects via `new T()`
    // and returns a COM interface pointer matching the requested IID (riid).
    //
    // NOTE: This is "sample-grade": it's intentionally explicit and avoids hidden
    // frameworks so readers can follow the COM rules.
    // -------------------------------------------------------------------------
    [ComVisible(true)] // This class *is* exposed to COM (the LocalServer registers it as the class object).
    internal class SimpleClassFactory<T> : IClassFactory where T : new()
    {
        public void CreateInstance(
            [MarshalAs(UnmanagedType.Interface)] object pUnkOuter,
            ref Guid riid,
            out IntPtr ppvObject)
        {
            // Validate:
            // - Is aggregation allowed? (only when riid == IID_IUnknown)
            // - Does T implement the requested interface IID?
            // - Determine which managed interface Type maps to riid.
            Type interfaceType = GetValidatedInterfaceType(typeof(T), ref riid, pUnkOuter);

            // Create the managed object.
            object obj = new T();

            // If the caller requested COM aggregation, create an aggregated COM callable wrapper (CCW)
            // whose "outer" is pUnkOuter and whose "inner" is our managed object.
            //
            // Aggregation rule reminder:
            // - If pUnkOuter != null, COM requires that the caller request IID_IUnknown.
            // - Requesting any other IID with a non-null pUnkOuter must fail with CLASS_E_NOAGGREGATION.
            if (pUnkOuter != null)
            {
                obj = CreateAggregatedObject(pUnkOuter, obj);
            }

            // Finally, return an interface pointer (IUnknown-derived) for the requested interface.
            ppvObject = GetObjectAsInterface(obj, interfaceType);
        }

        public void LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock)
        {
            // For a minimal sample:
            // - ignore lock requests
            // For production:
            // - maintain a lock count and keep the server alive while locked.
            // Docs: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iclassfactory-lockserver
        }

        // IID_IUnknown is the root COM interface. Every COM object must support it.
        // Docs (IUnknown): https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iunknown
        private static readonly Guid IID_IUnknown = Guid.Parse("00000000-0000-0000-C000-000000000046");

        private static Type GetValidatedInterfaceType(Type classType, ref Guid riid, object outer)
        {
            // If the caller asks for IID_IUnknown, we can just return it as "object"
            // and later use Marshal.GetIUnknownForObject().
            if (riid == IID_IUnknown)
            {
                return typeof(object);
            }

            // COM aggregation rule:
            // If pUnkOuter != null, the ONLY legal request is IID_IUnknown.
            // If any other IID is requested, the class factory must fail with
            // CLASS_E_NOAGGREGATION (0x80040110).
            //
            // Docs:
            // - COM error codes (CLASS_E_NOAGGREGATION): https://learn.microsoft.com/en-us/windows/win32/com/com-error-codes-1
            if (outer != null)
            {
                const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
                throw new COMException("Aggregation is only valid when requesting IID_IUnknown.", CLASS_E_NOAGGREGATION);
            }

            // Verify the class implements the desired interface IID.
            // In .NET, COM-visible interfaces typically have a GUID attribute, and `Type.GUID`
            // returns the interface IID used for COM.
            foreach (Type i in classType.GetInterfaces())
            {
                if (i.GUID == riid)
                {
                    return i;
                }
            }

            // If we get here, the object doesn't implement the requested interface.
            // In raw COM, you'd return E_NOINTERFACE (0x80004002). For simplicity we throw.
            // E_NOINTERFACE constant reference:
            // - COM error codes: https://learn.microsoft.com/en-us/windows/win32/com/com-error-codes-1
            throw new InvalidCastException("Requested interface is not implemented (E_NOINTERFACE).");
        }

        private static IntPtr GetObjectAsInterface(object obj, Type interfaceType)
        {
            // If the requested "interface type" is typeof(object), we treat that as IID_IUnknown.
            // Marshal.GetIUnknownForObject returns an IUnknown* with +1 refcount on the CCW.
            //
            // Docs:
            // - Marshal.GetIUnknownForObject: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.getiunknownforobject
            if (interfaceType == typeof(object))
            {
                return Marshal.GetIUnknownForObject(obj);
            }

            // Marshal.GetComInterfaceForObject returns a COM interface pointer for a specific
            // managed interface implemented by the object.
            //
            // CustomQueryInterfaceMode.Ignore means: do NOT call ICustomQueryInterface on the object
            // (if implemented) when resolving the interface pointer. This can avoid surprising
            // behavior in samples.
            //
            // Docs:
            // - Marshal.GetComInterfaceForObject: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.getcominterfaceforobject
            //
            // Note: Some overloads are marked Obsolete in newer target frameworks; it still works
            // and is commonly used in interop samples.
            IntPtr interfaceMaybe = Marshal.GetComInterfaceForObject(obj, interfaceType, CustomQueryInterfaceMode.Ignore);
            if (interfaceMaybe == IntPtr.Zero)
            {
                // E_NOINTERFACE
                throw new InvalidCastException("Marshal.GetComInterfaceForObject returned null (E_NOINTERFACE).");
            }

            return interfaceMaybe;
        }

        private static object CreateAggregatedObject(object pUnkOuter, object comObject)
        {
            // Aggregation is an advanced COM scenario where:
            // - The "outer" COM object controls the lifetime/identity (IUnknown)
            // - The "inner" object (our managed object) delegates IUnknown to the outer
            //
            // In .NET, Marshal.CreateAggregatedObject helps create an aggregated CCW.
            //
            // Docs:
            // - Marshal.CreateAggregatedObject: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.createaggregatedobject
            // - COM aggregation error code: https://learn.microsoft.com/en-us/windows/win32/com/com-error-codes-1 (CLASS_E_NOAGGREGATION)
            //
            // Step 1: Get the outer IUnknown*.
            IntPtr outerPtr = Marshal.GetIUnknownForObject(pUnkOuter);

            try
            {
                // Step 2: Create aggregated inner object; returns the inner IUnknown*.
                IntPtr innerPtr = Marshal.CreateAggregatedObject(outerPtr, comObject);

                // Step 3: Convert back to a managed COM callable wrapper reference.
                //
                // Docs:
                // - Marshal.GetObjectForIUnknown: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.getobjectforiunknown
                return Marshal.GetObjectForIUnknown(innerPtr);
            }
            finally
            {
                // We must Release() the IUnknown* we got from GetIUnknownForObject.
                //
                // Docs:
                // - Marshal.Release: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.release
                Marshal.Release(outerPtr);
            }
        }
    }
}
