use std::sync::Arc;

use anyhow::Result;
use clap::{Parser, Subcommand};
use teleport_core::TeleportEngine;
use teleport_protocol::{CoreCommand, CoreEvent, EngineConfig, PeerPermission};

#[derive(Parser)]
#[command(name = "teleport-cli", about = "Headless Teleport P2P test peer")]
struct Cli {
    #[arg(long, default_value = ".teleport-data")]
    data_dir: String,
    #[arg(long, default_value = ".teleport-share")]
    share_dir: String,
    #[arg(long, default_value = "Teleport CLI")]
    name: String,
    #[arg(long)]
    local_only: bool,
    #[arg(long)]
    auto_accept: bool,
    #[arg(long)]
    no_dpapi: bool,

    #[command(subcommand)]
    cmd: Command,
}

#[derive(Subcommand)]
enum Command {
    /// Run a headless peer and print its invite ticket until Ctrl+C.
    Run,
    /// Generate and print an invite ticket.
    Invite,
    /// Pair with a remote peer using an invite ticket.
    Pair { ticket: String },
    /// List files in a remote peer's share folder.
    Ls {
        peer_id: String,
        #[arg(default_value = "")]
        rel_path: String,
    },
    /// Push a local file to a remote peer's share folder.
    Push {
        peer_id: String,
        local_file: String,
        remote_path: Option<String>,
    },
    /// Pull a remote file to a local destination path.
    Pull {
        peer_id: String,
        remote_path: String,
        local_dest: String,
    },
}

#[tokio::main]
async fn main() -> Result<()> {
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("info")),
        )
        .init();

    let cli = Cli::parse();
    let engine = TeleportEngine::start(
        EngineConfig {
            data_dir: cli.data_dir,
            share_dir: cli.share_dir,
            display_name: cli.name,
            use_dpapi: !cli.no_dpapi,
            local_only: cli.local_only,
            auto_accept_pairs: cli.auto_accept,
            enable_mdns: None,
        },
        Arc::new(|ev| match ev {
            CoreEvent::TransferUpdated { progress } => {
                println!(
                    "[tx] {:?} {} {}/{} ({:?})",
                    progress.direction,
                    progress.rel_path,
                    progress.bytes_done,
                    progress.total_bytes,
                    progress.state
                );
            }
            CoreEvent::PeerConnected { endpoint_id, telemetry } => {
                println!("[peer+] {endpoint_id} ({:?} {:?}ms)", telemetry.mode, telemetry.rtt_ms);
            }
            CoreEvent::PairRequestReceived { request } => {
                println!(
                    "[pair?] {} ({}) SAS={}",
                    request.display_name, request.endpoint_id, request.sas_code
                );
            }
            _ => {}
        }),
    )
    .await?;

    match cli.cmd {
        Command::Run => {
            let invite = engine
                .execute_command(CoreCommand::CreateInviteTicket)
                .await?;
            println!("Endpoint ID: {}", engine.endpoint_id());
            println!("Invite Ticket:\n{}", invite["ticket"].as_str().unwrap_or(""));
            println!("Press Ctrl+C to stop...");
            tokio::signal::ctrl_c().await?;
        }
        Command::Invite => {
            let invite = engine
                .execute_command(CoreCommand::CreateInviteTicket)
                .await?;
            println!("{}", invite["ticket"].as_str().unwrap_or(""));
        }
        Command::Pair { ticket } => {
            let res = engine
                .execute_command(CoreCommand::PairWithTicket {
                    ticket,
                    permission: PeerPermission::FullPortal,
                    folder_mapping: None,
                })
                .await?;
            println!("{}", serde_json::to_string_pretty(&res)?);
        }
        Command::Ls { peer_id, rel_path } => {
            let res = engine
                .execute_command(CoreCommand::ListRemoteDir {
                    endpoint_id: peer_id,
                    rel_path,
                })
                .await?;
            println!("{}", serde_json::to_string_pretty(&res)?);
        }
        Command::Push {
            peer_id,
            local_file,
            remote_path,
        } => {
            let remote_rel_path = remote_path.unwrap_or_else(|| {
                std::path::Path::new(&local_file)
                    .file_name()
                    .map(|n| n.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "file.bin".into())
            });
            let res = engine
                .execute_command(CoreCommand::PushFile {
                    endpoint_id: peer_id,
                    local_path: local_file,
                    remote_rel_path,
                    transfer_id: None,
                })
                .await?;
            println!("{}", serde_json::to_string_pretty(&res)?);
        }
        Command::Pull {
            peer_id,
            remote_path,
            local_dest,
        } => {
            let res = engine
                .execute_command(CoreCommand::PullFile {
                    endpoint_id: peer_id,
                    remote_rel_path: remote_path,
                    local_dest_path: local_dest,
                    transfer_id: None,
                })
                .await?;
            println!("{}", serde_json::to_string_pretty(&res)?);
        }
    }

    engine.shutdown().await;
    Ok(())
}
