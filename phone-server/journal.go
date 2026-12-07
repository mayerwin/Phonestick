package main

import (
	"bufio"
	"encoding/json"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// journal records the temporary files of the writes in progress, one file per server
// process (journalDir/PID.jsonl), outside shared storage. A server killed outright leaves
// its journal behind: the next server to start finishes its complete files and removes the
// others (recover), then deletes the journal.
type journal struct {
	f *os.File
}

type record struct {
	Op     string `json:"op"` // add, full, part, done; undo (Temp is the undo log of Target)
	Temp   string `json:"temp"`
	Target string `json:"target,omitempty"`
	Fresh  bool   `json:"fresh,omitempty"`
}

type leftover struct {
	temp, target string
	full         bool
	undo         bool // temp is an undo log to apply to target
}

func openJournal(root string) *journal {
	os.MkdirAll(journalDir, 0700)
	f, err := os.OpenFile(filepath.Join(journalDir, bootID()+"-"+strconv.Itoa(os.Getpid())+".jsonl"), os.O_CREATE|os.O_WRONLY|os.O_TRUNC|os.O_APPEND, 0600)
	if err != nil {
		return &journal{} // no journal: writes still work, only recovery after a kill is lost
	}
	return &journal{f: f}
}

// write appends a record. Adds and ends are synced to storage; completeness changes, which
// can come with every write of a copy, are not (they reach storage moments later anyway,
// and survive this process being killed).
func (j *journal) write(r record) {
	if j.f == nil {
		return
	}
	b, _ := json.Marshal(r)
	j.f.Write(append(b, '\n'))
	if r.Op == "add" || r.Op == "undo" || r.Op == "done" {
		j.f.Sync()
	}
}

func (j *journal) add(temp, target string, fresh bool) {
	j.write(record{Op: "add", Temp: temp, Target: target, Fresh: fresh})
}

func (j *journal) full(temp string, full bool) {
	op := "part"
	if full {
		op = "full"
	}
	j.write(record{Op: op, Temp: temp})
}

func (j *journal) undo(log, target string) { j.write(record{Op: "undo", Temp: log, Target: target}) }

func (j *journal) done(temp string) { j.write(record{Op: "done", Temp: temp}) }

// sweep hands each unfinished file of servers no longer running to fix (true once handled),
// then deletes each such journal whose files were all handled.
func (j *journal) sweep(fix func(leftover) bool) {
	names, _ := filepath.Glob(filepath.Join(journalDir, "*.jsonl"))
	for _, name := range names {
		// "BOOT-PID.jsonl": a journal from before the phone restarted is never of a running
		// server, even if its process id is in use again. ("PID.jsonl" from older servers.)
		base := strings.TrimSuffix(filepath.Base(name), ".jsonl")
		boot := ""
		if i := strings.LastIndexByte(base, '-'); i >= 0 {
			boot, base = base[:i], base[i+1:]
		}
		pid, err := strconv.Atoi(base)
		if err != nil {
			continue
		}
		if boot == bootID() && (pid == os.Getpid() || running(pid)) || boot == "" && running(pid) {
			continue
		}
		state := map[string]*leftover{}
		var order []string
		f, err := os.Open(name)
		if err != nil {
			continue
		}
		sc := bufio.NewScanner(f)
		sc.Buffer(make([]byte, 64*1024), 1<<20)
		for sc.Scan() {
			var r record
			if json.Unmarshal(sc.Bytes(), &r) != nil {
				continue
			}
			switch r.Op {
			case "add", "undo":
				if _, ok := state[r.Temp]; !ok {
					order = append(order, r.Temp)
				}
				state[r.Temp] = &leftover{temp: r.Temp, target: r.Target, undo: r.Op == "undo"}
			case "full", "part":
				if l := state[r.Temp]; l != nil {
					l.full = r.Op == "full"
				}
			case "done":
				delete(state, r.Temp)
			}
		}
		f.Close()
		handled := true
		for _, t := range order {
			if l := state[t]; l != nil && !fix(*l) {
				handled = false
			}
		}
		if handled {
			os.Remove(name)
		}
	}
}

// bootID names this run of the phone (it changes at every restart), "0" if unknown.
func bootID() string {
	b, err := os.ReadFile("/proc/sys/kernel/random/boot_id")
	id := strings.ReplaceAll(strings.TrimSpace(string(b)), "-", "")
	if err != nil || len(id) < 8 {
		return "0"
	}
	return id[:8]
}

// mentions tells whether any journal names this file (as a temporary file or undo log).
func (j *journal) mentions(path string) bool {
	names, _ := filepath.Glob(filepath.Join(journalDir, "*.jsonl"))
	for _, name := range names {
		b, err := os.ReadFile(name)
		if err == nil && strings.Contains(string(b), path) {
			return true
		}
	}
	return false
}

// running tells whether a psftp process with this id is alive.
func running(pid int) bool {
	b, err := os.ReadFile("/proc/" + strconv.Itoa(pid) + "/cmdline")
	return err == nil && strings.Contains(string(b), "psftp")
}
