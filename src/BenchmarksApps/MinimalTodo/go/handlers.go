package main

import (
	"encoding/json"
	"log"
	"net/http"
	"regexp"
	"strconv"
)

var validID = regexp.MustCompile(`^[1-9][0-9]*$`)

// newHandler builds the application's router.
func newHandler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/todos", handleList)
	mux.HandleFunc("/todos/{id}", handleItem)
	mux.HandleFunc("/healthz", handleHealth)
	mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusNotFound)
	})
	return mux
}

func isRead(r *http.Request) bool {
	return r.Method == http.MethodGet || r.Method == http.MethodHead
}

func handleList(w http.ResponseWriter, r *http.Request) {
	if !isRead(r) {
		w.WriteHeader(http.StatusMethodNotAllowed)
		return
	}
	writeJSON(w, allTodos())
}

func handleItem(w http.ResponseWriter, r *http.Request) {
	raw := r.PathValue("id")
	if !validID.MatchString(raw) {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	id, err := strconv.Atoi(raw)
	if err != nil {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	todo, ok := findTodo(id)
	if !ok {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	if !isRead(r) {
		w.WriteHeader(http.StatusMethodNotAllowed)
		return
	}
	writeJSON(w, todo)
}

func handleHealth(w http.ResponseWriter, r *http.Request) {
	if !isRead(r) {
		w.WriteHeader(http.StatusMethodNotAllowed)
		return
	}
	w.Header().Set("Content-Type", "text/plain; charset=utf-8")
	_, _ = w.Write([]byte("ready"))
}

// writeJSON serializes v on every call; json.Marshal emits compact output with
// no trailing newline.
func writeJSON(w http.ResponseWriter, v any) {
	body, err := json.Marshal(v)
	if err != nil {
		log.Printf("error: serializing response: %v", err)
		w.WriteHeader(http.StatusInternalServerError)
		return
	}
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	if _, err := w.Write(body); err != nil {
		log.Printf("error: writing response: %v", err)
	}
}
