package grainwire

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// The ordering traces that every client's tests run. docs/client-conformance.md says how to read them.

const (
	goldenFiles = "../../docs/protocol-golden"
	traceTick   = 10
)

type trace struct {
	Name    string
	Options struct {
		GapWaitMs, SyncIntervalMs, SyncRetryMs *int
		MaxBuffered, MaxBufferedBytes          *int
	}
	Steps []traceStep
}

type traceStep struct {
	Ms       int
	Joined   bool
	Event    *traceMessage
	Snapshot *traceMessage
	InSync   bool
	Resynced *traceMessage
	NotGiven int64
	Gives    []string
	Current  *struct {
		RI, SE string
		Seq    int64
		H      *int64
	}
}

type traceMessage struct {
	RI, SE string
	Seq    int64
	At     *int64
	H      int64
	After  *int64
	Missed []int64
	Gap    bool
	// How many bytes the message counts for.
	Bytes int
}

func (m *traceMessage) stream() stream {
	return stream{m.RI, m.SE}
}

func (m *traceMessage) event() *eventMessage {
	return &eventMessage{stream: m.stream(), name: "changed", seq: m.Seq, h: m.H, size: m.Bytes}
}

func (m *traceMessage) snapshot() *snapshotMessage {
	s := &snapshotMessage{stream: m.stream(), at: *m.At, you: Member{Player: "p"}, h: m.H, after: m.After, gap: m.Gap}
	for _, h := range m.Missed {
		s.missed = append(s.missed, keptEvent{T: "said", H: h})
	}
	return s
}

func shown(actions []orderingAction) []string {
	var lines []string
	for _, action := range actions {
		switch {
		case action.event != nil:
			e := action.event
			lines = append(lines, fmt.Sprintf("event %s/%s/%d", e.ri, e.se, e.seq))
		case action.snapshot != nil:
			for _, kept := range action.snapshot.replayed {
				lines = append(lines, fmt.Sprintf("replayed %d", kept.H))
			}
			line := fmt.Sprintf("snapshot %s/%s/%d", action.snapshot.ri, action.snapshot.se, action.snapshot.at)
			if action.snapshot.historyGap {
				line += " gap"
			}
			lines = append(lines, line)
		default:
			lines = append(lines, "sync")
		}
	}
	return lines
}

// traceRun is one client that is told about one room.
type traceRun struct {
	engine *orderingEngine
	ticked int
}

func ms(milliseconds int) time.Duration {
	return time.Duration(milliseconds) * time.Millisecond
}

func (tr *trace) run() error {
	option := func(value *int, standard int) int {
		if value == nil {
			return standard
		}
		return *value
	}
	r := &traceRun{engine: newOrderingEngine(orderingOptions{
		gapWait:      ms(option(tr.Options.GapWaitMs, 250)),
		syncInterval: ms(option(tr.Options.SyncIntervalMs, 15_000)),
		syncRetry:    ms(option(tr.Options.SyncRetryMs, 2_000)),
		maxBuffered:  option(tr.Options.MaxBuffered, 2_000),

		maxBufferedBytes: int64(option(tr.Options.MaxBufferedBytes, 16_777_216)),
	}, 0)}

	for i, step := range tr.Steps {
		// What arrives at a moment comes before the tick of that moment, which may be a step of its own.
		if err := r.silentUntil(step.Ms - 1); err != nil {
			return fmt.Errorf("%s: before step %d: %w", tr.Name, i, err)
		}
		actions, err := r.apply(step)
		if err != nil {
			return fmt.Errorf("%s: step %d: %w", tr.Name, i, err)
		}
		if got, want := strings.Join(shown(actions), ", "), strings.Join(step.Gives, ", "); got != want {
			return fmt.Errorf("%s: step %d, at %d ms, gives [%s], not [%s]", tr.Name, i, step.Ms, got, want)
		}
		if step.Current != nil {
			current := r.engine.current()
			got := fmt.Sprint(current.ri, current.se, current.seq, place(current.h))
			want := fmt.Sprint(step.Current.RI, step.Current.SE, step.Current.Seq, place(step.Current.H))
			if got != want {
				return fmt.Errorf("%s: after step %d the client is at %s, not %s", tr.Name, i, got, want)
			}
		}
	}
	// The tick of the last moment, when the last step is something that arrives.
	if err := r.silentUntil(tr.Steps[len(tr.Steps)-1].Ms); err != nil {
		return fmt.Errorf("%s: after the last step: %w", tr.Name, err)
	}
	return nil
}

func place(h *int64) string {
	if h == nil {
		return "none"
	}
	return fmt.Sprint(*h)
}

// silentUntil checks that every tick the trace does not mention gives nothing.
func (r *traceRun) silentUntil(until int) error {
	for r.ticked+traceTick <= until {
		r.ticked += traceTick
		actions, err := r.tick(r.ticked)
		if err != nil {
			return err
		}
		if len(actions) > 0 {
			return fmt.Errorf("the tick at %d ms gives %v", r.ticked, shown(actions))
		}
	}
	return nil
}

func (r *traceRun) tick(now int) ([]orderingAction, error) {
	// The client sleeps until nextTick, so that has to be the very moment at which a tick asks for a sync.
	next, ok := r.engine.nextTick()
	actions := r.engine.tick(ms(now))
	if isDue := ok && ms(now) >= next; isDue != (len(actions) > 0) {
		return nil, fmt.Errorf("nextTick is %v at %d ms, and the tick gives %v", next, now, shown(actions))
	}
	return actions, nil
}

func (r *traceRun) apply(step traceStep) ([]orderingAction, error) {
	now := ms(step.Ms)
	switch {
	case step.Event != nil:
		return r.engine.receiveEvent(step.Event.event(), now), nil
	case step.Snapshot != nil:
		return r.engine.receiveSnapshot(step.Snapshot.snapshot(), now), nil
	case step.Resynced != nil:
		return r.engine.confirmResynced(step.Resynced.stream(), step.Resynced.At, now), nil
	case step.InSync:
		return r.engine.confirmInSync(now), nil
	case step.NotGiven != 0:
		r.engine.historyNotGiven(step.NotGiven)
	case step.Joined:
		r.engine.expectBaseline(now)
	default:
		r.ticked = step.Ms
		return r.tick(step.Ms)
	}
	return nil, nil
}

func Test_C33_the_ordering_traces_all_pass(t *testing.T) {
	for _, name := range []string{"stream.json", "history.json", "handler-queue.json", "random.json"} {
		t.Run(name, func(t *testing.T) {
			data, err := os.ReadFile(filepath.Join(goldenFiles, "ordering", name))
			if err != nil {
				t.Fatal(err)
			}
			var file struct{ Traces []trace }
			if err := json.Unmarshal(data, &file); err != nil {
				t.Fatal(err)
			}
			if len(file.Traces) == 0 || (name == "random.json" && len(file.Traces) != 300) {
				t.Fatalf("there are %d traces", len(file.Traces))
			}
			for _, trace := range file.Traces {
				if err := trace.run(); err != nil {
					t.Error(err)
				}
			}
		})
	}
}

func Test_a_trace_that_ends_when_something_arrives_is_checked_for_the_tick_of_that_moment(t *testing.T) {
	// Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
	at := int64(0)
	steps := []traceStep{
		{Ms: 0, Snapshot: &traceMessage{RI: "i1", SE: "e1", At: &at}, Gives: []string{"snapshot i1/e1/0"}},
		{Ms: 10, Event: &traceMessage{RI: "i1", SE: "e1", Seq: 2}},
		{Ms: 260, Event: &traceMessage{RI: "i1", SE: "e1", Seq: 3}},
	}
	err := (&trace{Name: "short", Steps: steps}).run()
	if err == nil || !strings.Contains(err.Error(), "short: after the last step: the tick at 260 ms") {
		t.Errorf("the short trace: %v", err)
	}
	if err := (&trace{Name: "whole", Steps: append(steps, traceStep{Ms: 260, Gives: []string{"sync"}})}).run(); err != nil {
		t.Errorf("the whole trace: %v", err)
	}
	wrong := append(steps, traceStep{Ms: 260})
	if err := (&trace{Name: "wrong", Steps: wrong}).run(); errors.Is(err, nil) {
		t.Error("a trace that gives something else passes")
	}
}

func Test_a_client_far_behind_holds_no_more_events_than_it_may(t *testing.T) {
	at := int64(0)
	engine := newOrderingEngine(orderingOptions{
		gapWait: 250, syncInterval: 15_000, syncRetry: 2_000, maxBuffered: 3, maxBufferedBytes: 100,
	}, 0)
	engine.receiveSnapshot((&traceMessage{RI: "i1", SE: "e1", At: &at}).snapshot(), 0)
	receive := func(seq int64) []string {
		return shown(engine.receiveEvent((&traceMessage{RI: "i1", SE: "e1", Seq: seq}).event(), 1))
	}
	for _, seq := range []int64{2, 3, 3, 4, 5} {
		equal(t, "what an event behind a gap gives", receive(seq), []string(nil))
	}

	// The oldest, 2, was dropped: event 1 gives only itself.
	equal(t, "event 1", receive(1), []string{"event i1/e1/1"})
	equal(t, "event 2", receive(2), []string{"event i1/e1/2", "event i1/e1/3", "event i1/e1/4", "event i1/e1/5"})
	equal(t, "events held", len(engine.buffer)+len(engine.bufferOrder), 0)
}
