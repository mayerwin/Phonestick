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
	Op     string `json:"op"` // add, full, part, done
	Temp   string `json:"temp"`
	Target string `json:"target,omitempty"`
	Fresh  bool   `json:"fresh,omitempty"`
}

type leftover struct {
	temp, target string
	full         bool
}

func openJournal(root string) *journal {
	os.MkdirAll(journalDir, 0700)
	f, err := os.OpenFile(filepath.Join(journalDir, strconv.Itoa(os.Getpid())+".jsonl"), os.O_CREATE|os.O_WRONLY|os.O_TRUNC|os.O_APPEND, 0600)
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
	if r.Op == "add" || r.Op == "done" {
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

func (j *journal) done(temp string) { j.write(record{Op: "done", Temp: temp}) }

// sweep hands each unfinished file of servers no longer running to fix (true once handled),
// then deletes each such journal whose files were all handled.
func (j *journal) sweep(fix func(leftover) bool) {
	names, _ := filepath.Glob(filepath.Join(journalDir, "*.jsonl"))
	for _, name := range names {
		pid, err := strconv.Atoi(strings.TrimSuffix(filepath.Base(name), ".jsonl"))
		if err != nil || pid == os.Getpid() || running(pid) {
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
			case "add":
				if _, ok := state[r.Temp]; !ok {
					order = append(order, r.Temp)
				}
				state[r.Temp] = &leftover{temp: r.Temp, target: r.Target}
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

// running tells whether a psftp process with this id is alive.
func running(pid int) bool {
	b, err := os.ReadFile("/proc/" + strconv.Itoa(pid) + "/cmdline")
	return err == nil && strings.Contains(string(b), "psftp")
}
