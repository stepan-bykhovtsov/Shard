Interface declaration

```
interface ConsoleInput {
    string readLine()
}

interface ConsoleOutput {
    void writeLine(string line)
}

interface Clock {
    int now()
}
```

Interface composition usage

```
interface Console : ConsoleInput, ConsoleOutput {
}
```

Interface implementation (one trait per impl)

```
Stub:Console {
    string readLine() = "demo input line"
    void writeLine(string line) {
        // Do nothing
    }
}
```

Function or method definition (global or inside type def)

```
string foo(int param1, string param2) {

}

string bar(int param1) = "abc"

string bar(int param2) by objectDeclaringFunction
```

Implementation delegation

```
Mixed:Console(ConsoleInput input, ConsoleOutput output) {
    string readLine() by input
    string writeLine() by output
}
```

Object `uses`
```
interface Random {
    int nextInt()
}

// Object-wide DI-injection is used during instantiation of object
TimeBased:Random uses Clock clock {
    int nextInt() = (clock.time() * 42 - 13) % 8
}
```

Data-class definition

```
data Person {
    string name
    int age
}
```

Function `with`

```
void debugPerson(Person p) with ConsoleOutput out {
    out.writeLine($"Name: {p.name}, age: {p.age}")
}
```

Capability passing

```
// ConsoleOutput is required by debugPerson, so we must specify, that function uses it
// Still, as we don't use it by ourself, we don't specify name of corresponding object.
// In function signature we see clearly: some of underlying functions may use ConsoleOutput 
void doJob() with ConsoleOutput { 
    Person john = {name = "John", age = 19}
    debugPerson(john)
}
```

Capability management

```
void main(System system) {
    use system.console // console is property of System, returning Console obj
    doJob() // if we don't have ConsoleOutput in our virtual DI container, this won't compile
}
```

Complex capability management

```
void main(System system) {
    use system.console
    val real = Console // val is shortcut for `Console`, var is shortcut for `mut Console`
    doJob()
    {
        revoke Console
        use Console { // anonymous implementation syntax
            string stored = ""
            void writeLine(string str) { stored = str }
            string readLine() = stored
        }
        doJob()
        real.writeLine(Console.readLine()) // Console retrieves stub
    }
    doJob() // outside of block-of-code everything is unchanged.
}
```