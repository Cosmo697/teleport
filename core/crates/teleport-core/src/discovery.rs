use std::collections::{BTreeSet, HashMap};
use std::net::SocketAddr;
use std::str::FromStr;
use std::sync::{Arc, Mutex};

use anyhow::{Context, Result};
use iroh::address_lookup::MemoryLookup;
use iroh::{EndpointAddr, EndpointId, TransportAddr};
use mdns_sd::{ServiceDaemon, ServiceEvent, ServiceInfo};
use teleport_protocol::{CoreEvent, NearbyPeer};
use tracing::{debug, warn};

const SERVICE_TYPE: &str = "_teleport._udp.local.";

/// mDNS LAN/subnet discovery that advertises this Teleport node and feeds discovered peers
/// directly into `iroh::address_lookup::MemoryLookup` for instant direct connections.
pub struct MdnsDiscovery {
    daemon: ServiceDaemon,
    fullname: String,
}

impl MdnsDiscovery {
    pub fn start(
        self_id: EndpointId,
        display_name: &str,
        udp_port: u16,
        memory_lookup: MemoryLookup,
        event_cb: Arc<dyn Fn(CoreEvent) + Send + Sync>,
    ) -> Result<Self> {
        let daemon = ServiceDaemon::new().context("start mdns-sd daemon")?;
        let id_str = self_id.to_string();
        let short_id: String = id_str.chars().take(12).collect();
        let instance_name = format!("teleport-{short_id}");
        let host_name = format!("{instance_name}.local.");

        let mut props = HashMap::new();
        props.insert("id".to_string(), id_str.clone());
        props.insert("name".to_string(), display_name.to_string());
        props.insert("port".to_string(), udp_port.to_string());

        let service_info = ServiceInfo::new(
            SERVICE_TYPE,
            &instance_name,
            &host_name,
            "",
            udp_port,
            props,
        )
        .context("build mDNS ServiceInfo")?
        .enable_addr_auto();

        let fullname = service_info.get_fullname().to_string();
        daemon
            .register(service_info)
            .context("register mDNS service")?;

        let receiver = daemon
            .browse(SERVICE_TYPE)
            .context("browse mDNS service type")?;

        let known_by_fullname: Arc<Mutex<HashMap<String, String>>> =
            Arc::new(Mutex::new(HashMap::new()));

        std::thread::Builder::new()
            .name("teleport-mdns".into())
            .spawn(move || {
                while let Ok(event) = receiver.recv() {
                    match event {
                        ServiceEvent::ServiceResolved(info) => {
                            let Some(peer_id_str) = info.get_property_val_str("id") else {
                                continue;
                            };
                            if peer_id_str == id_str {
                                continue; // ignore self
                            }
                            let Ok(peer_id) = EndpointId::from_str(peer_id_str) else {
                                continue;
                            };
                            let peer_name = info
                                .get_property_val_str("name")
                                .unwrap_or("Nearby Peer")
                                .to_string();
                            let port = info.get_port();

                            let mut addrs = BTreeSet::new();
                            let mut addr_strings = Vec::new();
                            for scoped_ip in info.get_addresses() {
                                let ip = scoped_ip.to_ip_addr();
                                let sa = SocketAddr::new(ip, port);
                                addrs.insert(TransportAddr::Ip(sa));
                                addr_strings.push(sa.to_string());
                            }
                            if addrs.is_empty() {
                                continue;
                            }

                            memory_lookup.add_endpoint_info(EndpointAddr {
                                id: peer_id,
                                addrs,
                            });
                            known_by_fullname
                                .lock()
                                .unwrap()
                                .insert(info.get_fullname().to_string(), peer_id_str.to_string());

                            debug!(peer_id = peer_id_str, name = peer_name, "mDNS resolved peer");
                            event_cb(CoreEvent::NearbyPeerDiscovered {
                                peer: NearbyPeer {
                                    endpoint_id: peer_id_str.to_string(),
                                    display_name: peer_name,
                                    addrs: addr_strings,
                                },
                            });
                        }
                        ServiceEvent::ServiceRemoved(_ty, removed_fullname) => {
                            if let Some(peer_id_str) =
                                known_by_fullname.lock().unwrap().remove(&removed_fullname)
                            {
                                event_cb(CoreEvent::NearbyPeerLost {
                                    endpoint_id: peer_id_str,
                                });
                            }
                        }
                        _ => {}
                    }
                }
            })
            .context("spawn mDNS listener thread")?;

        Ok(Self { daemon, fullname })
    }

    pub fn shutdown(self) {
        if let Err(e) = self.daemon.unregister(&self.fullname) {
            warn!(error = %e, "mDNS unregister warning");
        }
        let _ = self.daemon.shutdown();
    }
}
