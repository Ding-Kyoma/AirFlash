//! Best-effort Windows WLAN media streaming mode for the receiver's route.
//!
//! The request belongs to a native WLAN client handle. Closing the handle
//! relinquishes only our request; other clients can independently request the
//! same mode. No adapter preferences, background-scan policy or registry values
//! are changed. See Microsoft WLAN_INTF_OPCODE (media_streaming_mode).
use std::{ffi::c_void, net::IpAddr};
use windows::Win32::Foundation::{FreeLibrary, HANDLE, HMODULE};
use windows::Win32::NetworkManagement::{
    IpHelper::{ConvertInterfaceIndexToLuid, ConvertInterfaceLuidToGuid, GetBestInterfaceEx},
    Ndis::NET_LUID_LH,
    WiFi::{
        WLAN_INTERFACE_INFO, WLAN_INTERFACE_INFO_LIST, WLAN_INTF_OPCODE,
        wlan_interface_state_connected, wlan_intf_opcode_media_streaming_mode,
    },
};
use windows::Win32::Networking::WinSock::{
    AF_INET, AF_INET6, IN_ADDR, IN_ADDR_0, IN6_ADDR, IN6_ADDR_0, SOCKADDR, SOCKADDR_IN,
    SOCKADDR_IN6,
};
use windows::Win32::System::LibraryLoader::{
    GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
};
use windows_core::GUID;

// WLAN is an optional OS component (notably on Windows Server). Resolve the
// documented entry points from System32 at runtime so a missing DLL cannot
// prevent the engine from starting on an otherwise supported wired system.
type Open = unsafe extern "system" fn(u32, *const c_void, *mut u32, *mut HANDLE) -> u32;
type Close = unsafe extern "system" fn(HANDLE, *const c_void) -> u32;
type EnumInterfaces =
    unsafe extern "system" fn(HANDLE, *const c_void, *mut *mut WLAN_INTERFACE_INFO_LIST) -> u32;
type FreeMemory = unsafe extern "system" fn(*const c_void);
type SetInterface = unsafe extern "system" fn(
    HANDLE,
    *const GUID,
    WLAN_INTF_OPCODE,
    u32,
    *const c_void,
    *const c_void,
) -> u32;

struct Library(HMODULE);

impl Drop for Library {
    fn drop(&mut self) {
        // SAFETY: exactly one owned LoadLibraryExW reference.
        let _ = unsafe { FreeLibrary(self.0) };
    }
}

struct WlanApi {
    _library: Library,
    open: Open,
    close: Close,
    enumerate: EnumInterfaces,
    free: FreeMemory,
    set: SetInterface,
}

impl WlanApi {
    fn load() -> Option<Self> {
        // SAFETY: search only System32, avoiding an application/current-directory
        // DLL search and preserving a no-WLAN fallback on servers.
        let library = Library(
            unsafe {
                LoadLibraryExW(
                    windows::core::w!("wlanapi.dll"),
                    None,
                    LOAD_LIBRARY_SEARCH_SYSTEM32,
                )
            }
            .ok()?,
        );
        macro_rules! resolve {
            ($name:literal, $ty:ty) => {{
                // SAFETY: each type matches the SDK declaration. The library
                // owner below outlives every call through these pointers.
                unsafe {
                    std::mem::transmute::<unsafe extern "system" fn() -> isize, $ty>(
                        GetProcAddress(library.0, windows::core::s!($name))?,
                    )
                }
            }};
        }
        Some(Self {
            open: resolve!("WlanOpenHandle", Open),
            close: resolve!("WlanCloseHandle", Close),
            enumerate: resolve!("WlanEnumInterfaces", EnumInterfaces),
            free: resolve!("WlanFreeMemory", FreeMemory),
            set: resolve!("WlanSetInterface", SetInterface),
            _library: library,
        })
    }
}

/// The route lookup is read-only and uses the OS's selected outgoing interface.
/// Link-local IPv6 addresses without a scope cannot unambiguously identify a route.
fn route_guid(peer: IpAddr) -> Option<GUID> {
    if peer.is_loopback() || peer.is_unspecified() || peer.is_multicast() {
        return None;
    }
    let mut index = 0u32;
    let result = match peer {
        IpAddr::V4(ip) => {
            let address = SOCKADDR_IN {
                sin_family: AF_INET,
                sin_addr: IN_ADDR {
                    S_un: IN_ADDR_0 {
                        S_addr: u32::from_ne_bytes(ip.octets()),
                    },
                },
                ..Default::default()
            };
            // SAFETY: the address lives through the call and its family tells
            // Windows the size of the concrete sockaddr.
            unsafe { GetBestInterfaceEx((&raw const address).cast::<SOCKADDR>(), &mut index) }
        }
        IpAddr::V6(ip) => {
            if ip.is_unicast_link_local() {
                return None;
            }
            let address = SOCKADDR_IN6 {
                sin6_family: AF_INET6,
                sin6_addr: IN6_ADDR {
                    u: IN6_ADDR_0 { Byte: ip.octets() },
                },
                ..Default::default()
            };
            // SAFETY: same as the IPv4 branch, with an AF_INET6 sockaddr.
            unsafe { GetBestInterfaceEx((&raw const address).cast::<SOCKADDR>(), &mut index) }
        }
    };
    if result != 0 {
        return None;
    }
    let mut luid = NET_LUID_LH::default();
    let mut guid = GUID::default();
    // SAFETY: both output pointers refer to initialized writable values.
    unsafe {
        if ConvertInterfaceIndexToLuid(index, &mut luid).0 != 0
            || ConvertInterfaceLuidToGuid(&luid, &mut guid).0 != 0
        {
            return None;
        }
    }
    Some(guid)
}

/// Filter the route interfaces against the current connected WLAN interfaces.
/// Deduplicate stereo/multi-room routes and never set mode on unrelated Wi-Fi.
fn selected_interfaces(routes: &[GUID], connected: &[GUID]) -> Vec<GUID> {
    let mut result = Vec::new();
    for route in routes {
        if connected.contains(route) && !result.contains(route) {
            result.push(*route);
        }
    }
    result
}

struct InterfaceList<'a>(*mut WLAN_INTERFACE_INFO_LIST, &'a WlanApi);

impl Drop for InterfaceList<'_> {
    fn drop(&mut self) {
        // SAFETY: successful WlanEnumInterfaces allocates this non-null list.
        // The borrow keeps the DLL loaded until the list is released.
        unsafe { (self.1.free)(self.0.cast()) };
    }
}

/// One lease per live transport attempt. It is dropped on normal stop,
/// failed setup, standby, retry, or cancellation, including engine shutdown.
pub(crate) struct MediaStreamingLease {
    handle: HANDLE,
    api: WlanApi,
}

impl MediaStreamingLease {
    pub(crate) fn acquire(peers: &[IpAddr]) -> Option<Self> {
        let routes: Vec<_> = peers.iter().filter_map(|&peer| route_guid(peer)).collect();
        if routes.is_empty() {
            return None;
        }
        let api = WlanApi::load()?;
        let mut handle = HANDLE::default();
        let mut version = 0u32;
        // SAFETY: output objects are valid; the returned handle is owned by
        // the guard and closed on every exit path, including failed requests.
        if unsafe { (api.open)(2, std::ptr::null(), &mut version, &mut handle) } != 0 {
            return None;
        }
        let lease = Self { handle, api };
        let mut list = std::ptr::null_mut();
        // SAFETY: out pointer is valid; the list is owned by InterfaceList.
        if unsafe { (lease.api.enumerate)(handle, std::ptr::null(), &mut list) } != 0
            || list.is_null()
        {
            return None;
        }
        let list = InterfaceList(list, &lease.api);
        // SAFETY: WLAN_INTERFACE_INFO_LIST is a variable-length native list.
        // The API guarantees dwNumberOfItems initialized entries on success.
        let connected: Vec<_> = unsafe {
            let count = (*list.0).dwNumberOfItems as usize;
            let first = (&raw const (*list.0).InterfaceInfo).cast::<WLAN_INTERFACE_INFO>();
            std::slice::from_raw_parts(first, count)
                .iter()
                .filter(|info| info.isState == wlan_interface_state_connected)
                .map(|info| info.InterfaceGuid)
                .collect()
        };
        drop(list);
        let enabled = 1i32; // Win32 BOOL TRUE
        let mut acquired = 0usize;
        for guid in selected_interfaces(&routes, &connected) {
            // SAFETY: GUID and BOOL are valid for this call. Failures are
            // deliberately nonfatal (service unavailable, disconnect, policy).
            let result = unsafe {
                (lease.api.set)(
                    handle,
                    &guid,
                    wlan_intf_opcode_media_streaming_mode,
                    std::mem::size_of_val(&enabled) as u32,
                    (&raw const enabled).cast(),
                    std::ptr::null(),
                )
            };
            if result == 0 {
                acquired += 1;
            }
        }
        if acquired == 0 {
            // Drop immediately for wired routes or unsupported adapters.
            return None;
        }
        eprintln!("WLAN media streaming mode requested for {acquired} receiver route(s)");
        Some(lease)
    }
}

impl Drop for MediaStreamingLease {
    fn drop(&mut self) {
        // SAFETY: exactly one owned handle, never shared with another client.
        // Do not set FALSE: closing relinquishes this client's own request.
        unsafe { (self.api.close)(self.handle, std::ptr::null()) };
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn selects_only_connected_receiver_routes_once() {
        let wlan_a = GUID::from_u128(1);
        let wlan_b = GUID::from_u128(2);
        let wired = GUID::from_u128(3);
        let unrelated_wifi = GUID::from_u128(4);
        assert_eq!(
            selected_interfaces(
                &[wired, wlan_b, wlan_a, wlan_b],
                &[wlan_a, wlan_b, unrelated_wifi]
            ),
            vec![wlan_b, wlan_a]
        );
        assert!(selected_interfaces(&[wired], &[wlan_a]).is_empty());
        assert!(selected_interfaces(&[wlan_a], &[]).is_empty());
    }

    #[test]
    fn no_wlan_request_for_loopback_unspecified_or_unscoped_link_local() {
        let peers: Vec<IpAddr> = ["127.0.0.1", "::1", "0.0.0.0", "::", "fe80::1", "224.0.0.1"]
            .into_iter()
            .map(|ip| ip.parse().unwrap())
            .collect();
        assert!(peers.iter().all(|&peer| route_guid(peer).is_none()));
        assert!(MediaStreamingLease::acquire(&peers).is_none());
        assert!(MediaStreamingLease::acquire(&[]).is_none());
    }
}
