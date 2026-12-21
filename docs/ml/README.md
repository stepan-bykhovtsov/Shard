The project in future may be used to fine-tune some small model. So, we're already starting to collect training data

The comment above function or type with `# Description` or `#Description` tag will be treated as a function description in prompts like: 
`Describe following code: ` or `Please, write a ...`. It should contain general description of functions: either (or all of): 
description, contract, parameters, return type, type parameters, return type, error's descriptions.

The comment above function or type with `# Shard analysis` (or anything containing "shard") tag will be treated as function shard-specific description.
It should cover some idiomatic stuff, distinctive features and unique constructions (like `use`, `uses` or `with`)
Typical prompts: `Explain why ...`, `How to do ... idiomatically?`

The comment in file with tag `# File shard analysis` (or anything containing "shard" and "file") tag will be treated as a
general file comment. 