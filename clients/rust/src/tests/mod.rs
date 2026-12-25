//! Most tests need no server. Those in `live` and `connection` start the one in `tests/GrainWire.TestHost`.

mod connecting;
mod connection;
mod golden;
mod history;
mod host;
mod live;
mod mqtt;
mod network;
mod ordering;
mod pause;
mod rooms;
mod scripted;
mod slow_app;
mod user_channel;
