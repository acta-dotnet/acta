# How to pass one plain value as the input

## Remember

- A scalar is stored as its JSON value: `"hello"`, `42`, `true`. JSON has no NaN or Infinity, so an enqueue of either throws.
- The name in `[Job("shout")]` and the namespace in `[assembly: JobNamespace("scalar-input")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
