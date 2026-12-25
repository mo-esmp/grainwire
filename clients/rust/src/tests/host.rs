//! The real server the live tests run against: `tests/GrainWire.TestHost`, which also loses messages and cuts connections when
//! told to. One is started for the whole test run, and it stops when that ends.

use std::env;
use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::sync::LazyLock;
use std::thread;
use std::time::{Duration, Instant};

use tokio::task::spawn_blocking;

use crate::Client;

pub(super) struct TestHost {
    pub(super) port: u16,
    /// Its standard input ends with this process, and the server with that.
    _server: Child,
}

static HOST: LazyLock<TestHost> = LazyLock::new(TestHost::start);

/// The server, which is started when a test first asks for it.
pub(super) async fn host() -> &'static TestHost {
    spawn_blocking(|| &*HOST).await.unwrap()
}

impl TestHost {
    fn start() -> Self {
        // The test host is built for net10.0 and net11.0.
        let framework = env::var("GRAINWIRE_TEST_FRAMEWORK").unwrap_or("net11.0".to_owned());
        let project = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/GrainWire.TestHost");
        let assembly = project.join(format!("bin/Debug/{framework}/GrainWire.TestHost.dll"));
        if !assembly.exists() {
            let mut build = Command::new("dotnet");
            let status = build.arg("build").arg(&project).args(["-f", &framework, "-v", "q"]).status().unwrap();
            assert!(status.success(), "tests/GrainWire.TestHost cannot be built");
        }

        // A port that was free a moment ago.
        let port = TcpListener::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port();
        let mut command = Command::new("dotnet");
        command.arg(assembly).args(["--port", &port.to_string(), "--until-input-ends"]);
        let server = command.stdin(Stdio::piped()).stdout(Stdio::null()).spawn().unwrap();
        let started = Instant::now();
        while ask(port, "GET", "health").is_err() {
            assert!(started.elapsed() < Duration::from_secs(90), "the test host does not start");
            thread::sleep(Duration::from_millis(250));
        }
        Self { port, _server: server }
    }

    pub(super) fn url(&self) -> String {
        format!("ws://127.0.0.1:{}/mqtt", self.port)
    }

    /// Loses the next messages of this type to the client.
    pub(super) async fn drop(&self, client: &Client, kind: &str, count: u32) {
        self.control(format!("drop?clientId={}&type={kind}&count={count}", client.id())).await;
    }

    /// Cuts the client's connection, like a network failure.
    pub(super) async fn disconnect(&self, client: &Client) {
        self.control(format!("disconnect?clientId={}", client.id())).await;
    }

    /// Sends a user a notice from code on the server. Returns what became of it.
    pub(super) async fn notify(&self, player: &str, game: &str, keep: bool, pad: usize) -> String {
        self.control(format!("notify?player={player}&name=invite&game={game}&keep={keep}&pad={pad}")).await
    }

    async fn control(&self, path: String) -> String {
        let port = self.port;
        spawn_blocking(move || ask(port, "POST", &format!("control/{path}")).unwrap()).await.unwrap()
    }
}

fn ask(port: u16, method: &str, path: &str) -> Result<String, String> {
    let exchange = || {
        let mut stream = TcpStream::connect(("127.0.0.1", port))?;
        stream.set_read_timeout(Some(Duration::from_secs(30)))?;
        write!(stream, "{method} /{path} HTTP/1.0\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\n\r\n")?;
        let mut answer = String::new();
        stream.read_to_string(&mut answer)?;
        Ok(answer)
    };
    let answer = exchange().map_err(|error: std::io::Error| error.to_string())?;
    let (head, body) = answer.split_once("\r\n\r\n").ok_or("there is no answer")?;
    if head.contains(" 200 ") { Ok(body.to_owned()) } else { Err(format!("{path} failed: {answer}")) }
}

/// Waits until something is true, and fails when that takes too long.
pub(super) async fn until(what: &str, mut is_true: impl FnMut() -> bool) {
    let started = Instant::now();
    while !is_true() {
        assert!(started.elapsed() < Duration::from_secs(15), "timed out waiting for: {what}");
        tokio::time::sleep(Duration::from_millis(5)).await;
    }
}
