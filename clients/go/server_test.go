package grainwire

import (
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"testing"
	"time"
)

// The real server the live tests run against: tests/GrainWire.TestHost, which also loses messages and cuts connections when
// told to. One is started for the whole test run.

type testServer struct {
	port    int
	process *exec.Cmd
}

var (
	startServer = sync.OnceValues(newServer)
	running     *testServer
)

func newServer() (*testServer, error) {
	framework := os.Getenv("GRAINWIRE_TEST_FRAMEWORK") // the test host is built for net10.0 and net11.0
	if framework == "" {
		framework = "net11.0"
	}
	project := filepath.Join("..", "..", "tests", "GrainWire.TestHost")
	assembly := filepath.Join(project, "bin", "Debug", framework, "GrainWire.TestHost.dll")
	if _, err := os.Stat(assembly); err != nil {
		if output, err := exec.Command("dotnet", "build", project, "-f", framework, "-v", "q").CombinedOutput(); err != nil {
			return nil, fmt.Errorf("the test server cannot be built: %w\n%s", err, output)
		}
	}

	// A port that was free a moment ago.
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return nil, err
	}
	port := listener.Addr().(*net.TCPAddr).Port
	listener.Close()
	process := exec.Command("dotnet", assembly, "--port", fmt.Sprint(port))
	if err := process.Start(); err != nil {
		return nil, err
	}
	server := &testServer{port, process}
	for started := time.Now(); ; time.Sleep(250 * time.Millisecond) {
		if _, err = server.ask(http.MethodGet, "health", nil); err == nil {
			running = server
			return server, nil
		}
		if time.Since(started) > 90*time.Second {
			process.Process.Kill()
			return nil, fmt.Errorf("the test server does not start: %w", err)
		}
	}
}

func TestMain(m *testing.M) {
	code := m.Run()
	if left := leftRunning(); code == 0 && left != "" {
		fmt.Println("FAIL: closed clients have left something running:\n" + left)
		code = 1
	}
	if running != nil {
		running.process.Process.Kill()
		running.process.Wait()
	}
	os.Exit(code)
}

// leftRunning returns the goroutines of the client that are still there two seconds after the last test.
func leftRunning() string {
	left := ""
	for started := time.Now(); time.Since(started) < 2*time.Second; time.Sleep(20 * time.Millisecond) {
		stacks := make([]byte, 1<<20)
		stacks = stacks[:runtime.Stack(stacks, true)]
		left = ""
		for stack := range strings.SplitSeq(string(stacks), "\n\n") {
			if strings.Contains(stack, "/clients/go.(*") || strings.Contains(stack, "coder/websocket") {
				left += stack + "\n\n"
			}
		}
		if left == "" {
			break
		}
	}
	return left
}

func liveServer(t *testing.T) *testServer {
	t.Helper()
	server, err := startServer()
	if err != nil {
		t.Fatal(err)
	}
	return server
}

func (s *testServer) url() string {
	return fmt.Sprintf("ws://127.0.0.1:%d/mqtt", s.port)
}

func (s *testServer) ask(method, path string, query url.Values) (string, error) {
	request, err := http.NewRequest(method, fmt.Sprintf("http://127.0.0.1:%d/%s?%s", s.port, path, query.Encode()), nil)
	if err != nil {
		return "", err
	}
	client := http.Client{Timeout: 30 * time.Second}
	response, err := client.Do(request)
	if err != nil {
		return "", err
	}
	defer response.Body.Close()
	text, err := io.ReadAll(response.Body)
	if err == nil && response.StatusCode != http.StatusOK {
		err = fmt.Errorf("%s failed: %s %s", path, response.Status, text)
	}
	return string(text), err
}

func (s *testServer) control(t *testing.T, path string, query url.Values) string {
	t.Helper()
	answer, err := s.ask(http.MethodPost, "control/"+path, query)
	if err != nil {
		t.Fatal(err)
	}
	return answer
}

// drop loses the next messages of this type to the client.
func (s *testServer) drop(t *testing.T, client *Client, kind string, count int) {
	t.Helper()
	s.control(t, "drop", url.Values{"clientId": {client.ID()}, "type": {kind}, "count": {fmt.Sprint(count)}})
}

// disconnect cuts the client's connection, like a network failure.
func (s *testServer) disconnect(t *testing.T, client *Client) {
	t.Helper()
	s.control(t, "disconnect", url.Values{"clientId": {client.ID()}})
}

// notify sends a notice to a user, and returns what became of it.
func (s *testServer) notify(t *testing.T, player, game string, keep bool, pad int) string {
	t.Helper()
	return s.control(t, "notify", url.Values{
		"player": {player}, "name": {"invite"}, "game": {game}, "keep": {fmt.Sprint(keep)}, "pad": {fmt.Sprint(pad)},
	})
}

// until waits until something is true, and fails when that takes too long.
func until(t *testing.T, what string, isTrue func() bool) {
	t.Helper()
	for started := time.Now(); !isTrue(); time.Sleep(5 * time.Millisecond) {
		if time.Since(started) > 15*time.Second {
			t.Fatalf("timed out waiting for: %s", what)
		}
	}
}
