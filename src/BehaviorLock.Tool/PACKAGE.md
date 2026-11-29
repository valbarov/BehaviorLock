# BehaviorLock.Tool

The command line tool for the profile files of [BehaviorLock](https://github.com/valbarov/BehaviorLock).

```
dotnet tool install --global BehaviorLock.Tool
```

## egress

BehaviorLock checks the outbound calls of every `HttpClient` inside the app. It cannot see a raw socket, native
code, or an attacker who runs code in the process. The network can. The profile already names every host that
the app calls, so this command turns it into an allowlist for the network:

```
behaviorlock egress behavior.lock.json behavior.lock.approved.json --allow db.internal:5432
```

```
db.internal:5432
hooks.example.com:443
payments.example.com:443
```

| Format | Result |
|---|---|
| `--format list` | One `host:port` per line. This is the default |
| `--format json` | A list with the endpoints that call each address |
| `--format cilium` | A `CiliumNetworkPolicy` for Kubernetes. It needs `--selector app=your-app` |

The profile has only the outbound HTTP calls. Add every other address with `--allow`, for example the database.

Run `behaviorlock egress --help` for all options. The
[documentation](https://github.com/valbarov/BehaviorLock/blob/main/docs/egress.md) has the details and the limits.

## License

[Apache License 2.0](https://github.com/valbarov/BehaviorLock/blob/main/LICENSE)
