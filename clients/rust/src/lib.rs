//! The Rust client for [GrainWire](https://github.com/mo-esmp/grainwire): real-time rooms over MQTT, with each room's state
//! owned by an Orleans grain on the server.
//!
//! [`Client::connect`] makes a client, and [`Client::join`] joins a room. A [`Room`] is what the app does with it, and its
//! [`Updates`] are what it tells the app: events in order, each exactly once, and a fresh snapshot after a reconnect or a lost
//! message.
//!
//! ```no_run
//! use grainwire::{Client, JoinOptions, Options, Update};
//! use serde::Deserialize;
//!
//! #[derive(Deserialize)]
//! struct Moved { from: String, to: String }
//!
//! # async fn run() -> Result<(), grainwire::Error> {
//! let client = Client::connect("wss://example.com/mqtt", Options::new().token("alice")).await?;
//! let (room, mut updates) = client.join("chess", "42", JoinOptions::new().create(true)).await?;
//! room.request("move", &serde_json::json!({ "from": "e2", "to": "e4" })).await?;
//!
//! while let Some(update) = updates.next().await {
//!     match update {
//!         Update::Snapshot(snapshot) => println!("the board is {:?} now", snapshot.view),
//!         Update::Event(event) if event.name == "moved" => {
//!             let moved: Moved = event.data.decode()?;
//!             println!("{} to {}", moved.from, moved.to);
//!         }
//!         Update::Presence(member) => println!("{} is {:?}", member.player, member.status),
//!         Update::Closed(closed) => println!("the room is over: {}", closed.reason),
//!         _ => {}
//!     }
//! }
//! # Ok(())
//! # }
//! ```

/// Compiles the examples of the README.
#[cfg(doctest)]
#[doc = include_str!("../README.md")]
struct Readme;

mod client;
mod clock;
mod connection;
mod core;
mod error;
mod model;
mod mqtt;
mod options;
mod ordering;
mod protocol;
mod queue;
mod requests;
mod room;
mod room_core;
#[cfg(test)]
mod tests;
mod transport;
mod updates;
mod user_channel;

pub use client::Client;
pub use error::{ConnectError, Error};
pub use model::{
    ClientState, ClosedInfo, ClosedReason, Data, Event, HistoryPage, Member, PresenceStatus, Snapshot, Update,
};
pub use options::{HistoryOptions, JoinOptions, Options};
pub use room::Room;
pub use updates::{StateChanges, Updates};
pub use user_channel::UserChannel;
