//go:build linux

package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"strings"
	"syscall"
	"testing"
	"time"
)

// The helper runs only in a test subprocess. No helper mode, environment
// switch, or worker gate is compiled into the ordinary application binary.
func TestSignalHelper(t *testing.T) {
	if os.Getenv("MEP_TEST_HELPER") != "1" {
		return
	}
	flag.CommandLine = flag.NewFlagSet("medium-event-pipeline", flag.ExitOnError)
	os.Args = []string{os.Args[0], "-listen=127.0.0.1:0",
		"-sink=" + os.Getenv("MEP_TEST_SINK"), "-run-id=signal-test", "-profile=fixture"}
	os.Exit(run())
}

func TestLinuxSIGTERMFinalAccounting(t *testing.T) {
	for _, unfinished := range []bool{false, true} {
		t.Run(fmt.Sprintf("unfinished-intake-%v", unfinished), func(t *testing.T) {
			sink := httptest.NewServer(http.HandlerFunc(ackHandler))
			defer sink.Close()
			executable, err := os.Executable()
			if err != nil {
				t.Fatal(err)
			}
			command := exec.Command(executable, "-test.run=^TestSignalHelper$")
			command.Env = append(os.Environ(), "MEP_TEST_HELPER=1", "MEP_TEST_SINK="+sink.URL)
			var output bytes.Buffer
			command.Stdout = &output
			stderr, err := command.StderrPipe()
			if err != nil {
				t.Fatal(err)
			}
			if err := command.Start(); err != nil {
				t.Fatal(err)
			}
			waited := false
			defer func() {
				if !waited {
					_ = command.Process.Kill()
					_ = command.Wait()
				}
			}()
			address := make(chan string, 1)
			logsDone := make(chan struct{})
			go func() {
				defer close(logsDone)
				scanner := bufio.NewScanner(stderr)
				for scanner.Scan() {
					text := scanner.Text()
					if strings.HasPrefix(text, "listening=") {
						fields := strings.Fields(text)
						address <- strings.TrimPrefix(fields[0], "listening=")
					}
				}
			}()
			var host string
			select {
			case host = <-address:
			case <-time.After(4 * time.Second):
				t.Fatal("test process never became ready")
			}
			client := &http.Client{Timeout: 2 * time.Second}
			defer client.CloseIdleConnections()
			response, err := client.Post("http://"+host+"/events", "application/json", bytes.NewReader(wireEvent(1)))
			if err != nil {
				t.Fatal(err)
			}
			_, _ = io.Copy(io.Discard, response.Body)
			response.Body.Close()
			if response.StatusCode != 202 {
				t.Fatalf("child intake: %d", response.StatusCode)
			}
			var pending net.Conn
			if unfinished {
				c, err := net.DialTimeout("tcp", host, 2*time.Second)
				if err != nil {
					t.Fatal(err)
				}
				defer c.Close()
				pending = c
				_, err = io.WriteString(c, "POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Length: 1000\r\n\r\n{")
				if err != nil {
					t.Fatal(err)
				}
				deadline := time.Now().Add(3 * time.Second)
				for {
					resp, err := client.Get("http://" + host + "/stats")
					if err != nil {
						t.Fatal(err)
					}
					var current stats
					err = json.NewDecoder(resp.Body).Decode(&current)
					resp.Body.Close()
					if err != nil {
						t.Fatal(err)
					}
					if current.ActiveIntake == 1 {
						break
					}
					if time.Now().After(deadline) {
						t.Fatal("unfinished intake never became active")
					}
				}
			}
			if err := command.Process.Signal(syscall.SIGTERM); err != nil {
				t.Fatal(err)
			}
			if pending != nil {
				if err := pending.SetReadDeadline(time.Now().Add(2 * time.Second)); err != nil {
					t.Fatal(err)
				}
				response, err := http.ReadResponse(bufio.NewReader(pending), &http.Request{Method: http.MethodPost})
				if err != nil {
					t.Fatalf("unfinished intake did not receive a response: %v", err)
				}
				_, err = io.Copy(io.Discard, response.Body)
				response.Body.Close()
				if err != nil || response.StatusCode != http.StatusServiceUnavailable {
					t.Fatalf("unfinished intake status=%d err=%v, want 503", response.StatusCode, err)
				}
			}
			// The server is gone, so its open idle connection cannot be reused.
			client.CloseIdleConnections()
			exited := make(chan error, 1)
			go func() { exited <- command.Wait() }()
			select {
			case err := <-exited:
				waited = true
				if err != nil {
					t.Fatalf("SIGTERM exit: %v output=%s", err, output.String())
				}
			case <-time.After(4 * time.Second):
				_ = command.Process.Kill()
				<-exited
				waited = true
				t.Fatal("SIGTERM did not bound lifecycle shutdown")
			}
			<-logsDone
			var final stats
			if err := json.Unmarshal(output.Bytes(), &final); err != nil {
				t.Fatalf("missing final accounting: %v / %s", err, output.String())
			}
			cfg := fixtureProfile(t)
			checkStats(t, final, cfg)
			wantReceived, wantRejected := int64(1), int64(0)
			if unfinished {
				wantReceived, wantRejected = 2, 1
			}
			if final.Received != wantReceived || final.DrainRejected != wantRejected ||
				final.ActiveIntake != 0 || final.SinkAcknowledged != 1 || final.DrainDropped != 0 ||
				final.Queued+final.InFlight+final.PendingBatchEvents+final.SendingEvents != 0 {
				t.Fatalf("final lifecycle accounting: %+v", final)
			}
		})
	}
}
