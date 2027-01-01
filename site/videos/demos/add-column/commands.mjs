// What the film's terminal runs: $API is the host's address, $API_PID its
// process, and admin.headers holds the administrator's bearer token.
export const COMMANDS = {
  reload: "curl -X POST $API/_schema-reload -H @admin.headers -sw '\\nHTTP %{http_code}\\n'",
  process: 'ps -o pid,etime,comm -p $API_PID',
  rule: 'grep -n search $SETTINGS',
};
