package main

// Todo is a single read-only todo record. Field order defines the JSON property order.
type Todo struct {
	ID         int     `json:"id"`
	Title      string  `json:"title"`
	DueBy      *string `json:"dueBy"`
	IsComplete bool    `json:"isComplete"`
}

func date(s string) *string { return &s }

// fixture is initialized once at startup and never modified. It is an
// unexported array so handlers can only read it through the helpers below.
var fixture = [...]Todo{
	{ID: 1, Title: "Walk the dog", DueBy: nil, IsComplete: false},
	{ID: 2, Title: "Do the dishes", DueBy: date("2026-01-01"), IsComplete: false},
	{ID: 3, Title: "Do the laundry", DueBy: date("2026-01-02"), IsComplete: false},
	{ID: 4, Title: "Clean the bathroom", DueBy: nil, IsComplete: false},
	{ID: 5, Title: "Clean the car", DueBy: date("2026-01-03"), IsComplete: false},
}

// allTodos returns a copy of the fixture in ascending id order.
func allTodos() []Todo {
	out := make([]Todo, len(fixture))
	copy(out, fixture[:])
	return out
}

// findTodo returns a copy of the record with the given id.
func findTodo(id int) (Todo, bool) {
	for _, t := range fixture {
		if t.ID == id {
			return t, true
		}
	}
	return Todo{}, false
}
