// GENERATED from shared/test-proof/frameworks.json. Do not edit by hand.
// The test framework catalog every platform carries verbatim (docs/design/test-proof.md section 1); the "test proof"
// engine test checks it is byte for byte the shared file (line endings as Git stores them, LF).
// Regenerate from the repository root with:
//   { sed -n '1,7p' linux/core/test_catalog.hpp; printf 'inline constexpr const char* kCatalogJson = R"mason_catalog('; tr -d '\r' < shared/test-proof/frameworks.json; printf ')mason_catalog";\n}  // namespace mason::test_proof\n'; } > /tmp/c && mv /tmp/c linux/core/test_catalog.hpp
#pragma once
namespace mason::test_proof {
inline constexpr const char* kCatalogJson = R"mason_catalog({
  "version": 1,
  "frameworks": [
    {
      "key": "pytest", "name": "pytest", "language": "Python", "group": "python",
      "markers": [{"file": "pytest.ini"}, {"file": "conftest.py"}, {"file": "pyproject.toml", "contains": "pytest"}, {"file": "setup.cfg", "contains": "tool:pytest"},
                  {"file": "tox.ini", "contains": "pytest"}, {"file": "requirements*.txt", "contains": "pytest"}],
      "tests": ["**/test_*.py", "**/*_test.py", "**/conftest.py"],
      "program": [".venv/bin/python", "venv/bin/python", "python3", "python"],
      "command": "{program} -m pytest -q -p no:cacheprovider --junitxml={report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "nose2", "name": "nose2", "language": "Python", "group": "python",
      "markers": [{"file": "nose2.cfg"}, {"file": "unittest.cfg"}, {"file": "pyproject.toml", "contains": "nose2"}],
      "tests": ["**/test_*.py", "**/*_test.py"],
      "program": [".venv/bin/python", "venv/bin/python", "python3", "python"],
      "command": "{program} -m nose2 --plugin nose2.plugins.junitxml --junit-xml --junit-xml-path {report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "behave", "name": "Behave", "language": "Python", "group": "python-bdd",
      "markers": [{"file": "features/steps/*.py"}],
      "tests": ["features/**"],
      "program": [".venv/bin/behave", "venv/bin/behave", "behave"],
      "command": "{program} --no-capture --junit --junit-directory {reportDir}",
      "report": "{reportDir}/*.xml", "reader": "junit"
    },
    {
      "key": "unittest", "name": "unittest", "language": "Python", "group": "python",
      "markers": [{"file": "test_*.py"}, {"file": "tests/test_*.py"}, {"file": "test/test_*.py"}],
      "tests": ["**/test_*.py", "**/*_test.py"],
      "program": [".venv/bin/python", "venv/bin/python", "python3", "python"],
      "command": "{program} -m unittest discover -v",
      "report": "stdout", "reader": "unittest-text"
    },
    {
      "key": "jest", "name": "Jest", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "jest.config.*"}, {"file": "package.json", "contains": "\"jest\""}],
      "tests": ["**/*.test.*", "**/*.spec.*", "**/__tests__/**"],
      "program": ["node_modules/.bin/jest"],
      "command": "{program} --ci --json --outputFile={report}",
      "report": "{report}", "reader": "jest-json"
    },
    {
      "key": "vitest", "name": "Vitest", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "vitest.config.*"}, {"file": "package.json", "contains": "\"vitest\""}],
      "tests": ["**/*.test.*", "**/*.spec.*", "**/__tests__/**"],
      "program": ["node_modules/.bin/vitest"],
      "command": "{program} run --reporter=junit --outputFile={report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "mocha", "name": "Mocha", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": ".mocharc.*"}, {"file": "package.json", "contains": "\"mocha\""}],
      "tests": ["test/**", "**/*.test.*", "**/*.spec.*"],
      "program": ["node_modules/.bin/mocha"],
      "command": "{program} --reporter xunit --reporter-option output={report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "ava", "name": "AVA", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "ava.config.*"}, {"file": "package.json", "contains": "\"ava\""}],
      "tests": ["test/**", "**/*.test.*", "**/*.spec.*"],
      "program": ["node_modules/.bin/ava"],
      "command": "{program} --tap",
      "report": "stdout", "reader": "tap"
    },
    {
      "key": "jasmine", "name": "Jasmine", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "spec/support/jasmine.json"}, {"file": "package.json", "contains": "\"jasmine\""}],
      "tests": ["spec/**", "**/*.spec.*"],
      "program": ["node_modules/.bin/jasmine"],
      "command": "{program}",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "playwright", "name": "Playwright Test", "language": "JavaScript", "group": "javascript-e2e",
      "markers": [{"file": "playwright.config.*"}],
      "tests": ["**/*.spec.*", "**/*.test.*", "e2e/**", "tests/**"],
      "program": ["node_modules/.bin/playwright"],
      "command": "{program} test --reporter=line",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "bun", "name": "Bun test", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "bun.lockb"}, {"file": "bun.lock"}, {"file": "bunfig.toml"}],
      "tests": ["**/*.test.*", "**/*_test.*", "**/*.spec.*", "**/*_spec.*"],
      "program": ["bun"],
      "command": "{program} test --reporter=junit --reporter-outfile={report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "deno", "name": "Deno test", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "deno.json"}, {"file": "deno.jsonc"}],
      "tests": ["**/*_test.*", "**/*.test.*"],
      "program": ["deno"],
      "command": "{program} test -A --junit-path={report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "node-test", "name": "node:test", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "package.json", "contains": "node --test"}],
      "tests": ["**/*.test.*", "**/*-test.*", "**/*_test.*", "test/**"],
      "program": ["node"],
      "command": "{program} --test --test-reporter=junit --test-reporter-destination={report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "npm-test", "name": "npm test", "language": "JavaScript", "group": "javascript",
      "markers": [{"file": "package.json", "contains": "\"test\":", "lacks": "no test specified"}],
      "tests": ["**/*.test.*", "**/*.spec.*", "**/__tests__/**", "test/**"],
      "program": ["npm"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "gradle", "name": "Gradle", "language": "Java, Kotlin and Groovy", "group": "jvm",
      "markers": [{"file": "build.gradle"}, {"file": "build.gradle.kts"}],
      "tests": ["**/src/test/**", "**/src/*Test/**"],
      "program": ["./gradlew", "gradle"],
      "command": "{program} test --quiet --continue",
      "report": "**/build/test-results/**/*.xml", "reader": "junit"
    },
    {
      "key": "maven", "name": "Maven", "language": "Java, Kotlin and Scala", "group": "jvm",
      "markers": [{"file": "pom.xml"}],
      "tests": ["**/src/test/**"],
      "program": ["./mvnw", "mvn"],
      "command": "{program} -q -B test -Dsurefire.failIfNoSpecifiedTests=false -Dmaven.test.failure.ignore=true",
      "report": "**/target/surefire-reports/*.xml", "reader": "junit"
    },
    {
      "key": "sbt", "name": "sbt", "language": "Scala", "group": "jvm",
      "markers": [{"file": "build.sbt"}],
      "tests": ["**/src/test/**"],
      "program": ["sbt"],
      "command": "{program} -batch test",
      "report": "**/target/test-reports/*.xml", "reader": "junit"
    },
    {
      "key": "dotnet", "name": "dotnet test", "language": "C# and F#", "group": "dotnet",
      "markers": [{"file": "**/*.csproj", "contains": "Microsoft.NET.Test.Sdk"}, {"file": "**/*.fsproj", "contains": "Microsoft.NET.Test.Sdk"},
                  {"file": "**/*.csproj", "contains": "MSTest.Sdk"}],
      "tests": ["**/*Tests/**", "**/*Test/**", "**/*.Tests/**", "**/*.Test/**", "**/tests/**", "**/test/**"],
      "program": ["dotnet"],
      "command": "{program} test --logger trx --results-directory {reportDir}",
      "report": "{reportDir}/**/*.trx", "reader": "trx"
    },
    {
      "key": "go", "name": "go test", "language": "Go", "group": "go",
      "markers": [{"file": "go.mod"}],
      "tests": ["**/*_test.go", "**/testdata/**"],
      "program": ["go"],
      "command": "{program} test -json ./...",
      "report": "stdout", "reader": "go-json"
    },
    {
      "key": "nextest", "name": "cargo nextest", "language": "Rust", "group": "rust",
      "markers": [{"file": ".config/nextest.toml"}],
      "tests": ["tests/**", "**/tests/**", "benches/**"],
      "program": ["cargo-nextest"],
      "command": "cargo nextest run --no-fail-fast",
      "report": "stdout", "reader": "nextest-text"
    },
    {
      "key": "cargo", "name": "cargo test", "language": "Rust", "group": "rust",
      "markers": [{"file": "Cargo.toml"}],
      "tests": ["tests/**", "**/tests/**"],
      "program": ["cargo"],
      "command": "{program} test --no-fail-fast",
      "report": "stdout", "reader": "cargo-text"
    },
    {
      "key": "rspec", "name": "RSpec", "language": "Ruby", "group": "ruby-spec",
      "markers": [{"file": ".rspec"}, {"file": "spec/spec_helper.rb"}, {"file": "Gemfile", "contains": "rspec"}],
      "tests": ["spec/**"],
      "program": ["bin/rspec", "bundle exec rspec", "rspec"],
      "command": "{program} --format json --out {report}",
      "report": "{report}", "reader": "rspec-json"
    },
    {
      "key": "minitest", "name": "Minitest", "language": "Ruby", "group": "ruby-test",
      "markers": [{"file": "test/**/*_test.rb"}, {"file": "test/**/test_*.rb"}],
      "tests": ["test/**"],
      "program": ["bin/rake", "bundle exec rake", "rake"],
      "command": "{program} test TESTOPTS=-v",
      "report": "stdout", "reader": "minitest-text"
    },
    {
      "key": "cucumber", "name": "Cucumber", "language": "Ruby", "group": "ruby-bdd",
      "markers": [{"file": "features/step_definitions/*.rb"}],
      "tests": ["features/**"],
      "program": ["bin/cucumber", "bundle exec cucumber", "cucumber"],
      "command": "{program} --format junit --out {reportDir}",
      "report": "{reportDir}/*.xml", "reader": "junit"
    },
    {
      "key": "pest", "name": "Pest", "language": "PHP", "group": "php",
      "markers": [{"file": "composer.json", "contains": "pestphp/pest"}],
      "tests": ["tests/**"],
      "program": ["vendor/bin/pest"],
      "command": "{program} --log-junit {report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "phpunit", "name": "PHPUnit", "language": "PHP", "group": "php",
      "markers": [{"file": "phpunit.xml"}, {"file": "phpunit.xml.dist"}, {"file": "composer.json", "contains": "phpunit/phpunit"}],
      "tests": ["tests/**", "test/**"],
      "program": ["vendor/bin/phpunit", "phpunit"],
      "command": "{program} --log-junit {report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "codeception", "name": "Codeception", "language": "PHP", "group": "php-acceptance",
      "markers": [{"file": "codeception.yml"}, {"file": "codeception.dist.yml"}],
      "tests": ["tests/**"],
      "program": ["vendor/bin/codecept"],
      "command": "{program} run --no-interaction",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "swift", "name": "swift test", "language": "Swift", "group": "swift",
      "markers": [{"file": "Package.swift"}],
      "tests": ["Tests/**"],
      "program": ["swift"],
      "command": "{program} test --xunit-output {reportDir}/results.xml",
      "report": "{reportDir}/*.xml", "reader": "junit"
    },
    {
      "key": "ctest", "name": "CTest", "language": "C and C++", "group": "native",
      "markers": [{"file": "CMakeLists.txt", "contains": "add_test"}, {"file": "CMakeLists.txt", "contains": "enable_testing"}],
      "tests": ["test/**", "tests/**", "**/*_test.*", "**/*_tests.*", "**/test_*.*"],
      "program": ["ctest"],
      "buildDirs": ["build", "cmake-build-debug", "cmake-build-release", "out/build", "_build"],
      "command": "cmake --build {buildDir} && {program} --test-dir {buildDir} --output-on-failure --output-junit {report}",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "meson", "name": "Meson test", "language": "C and C++", "group": "native",
      "markers": [{"file": "meson.build", "contains": "test("}],
      "tests": ["test/**", "tests/**", "**/*_test.*", "**/*_tests.*", "**/test_*.*"],
      "program": ["meson"],
      "buildDirs": ["build", "builddir", "_build"],
      "command": "{program} test -C {buildDir}",
      "report": "{buildDir}/meson-logs/testlog.junit.xml", "reader": "junit"
    },
    {
      "key": "make", "name": "make test", "language": "C and C++", "group": "native",
      "markers": [{"file": "Makefile", "contains": "\ntest:"}, {"file": "Makefile", "contains": "\ncheck:"}],
      "tests": ["test/**", "tests/**", "**/*_test.*", "**/test_*.*"],
      "program": ["make"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "flutter", "name": "flutter test", "language": "Dart", "group": "dart",
      "markers": [{"file": "pubspec.yaml", "contains": "sdk: flutter"}],
      "tests": ["test/**", "integration_test/**"],
      "program": ["flutter"],
      "command": "{program} test --machine",
      "report": "stdout", "reader": "dart-json"
    },
    {
      "key": "dart", "name": "dart test", "language": "Dart", "group": "dart",
      "markers": [{"file": "pubspec.yaml", "lacks": "sdk: flutter"}],
      "tests": ["test/**"],
      "program": ["dart"],
      "command": "{program} test --reporter json",
      "report": "stdout", "reader": "dart-json"
    },
    {
      "key": "mix", "name": "ExUnit", "language": "Elixir", "group": "elixir",
      "markers": [{"file": "mix.exs"}],
      "tests": ["test/**"],
      "program": ["mix"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "rebar3", "name": "rebar3 EUnit", "language": "Erlang", "group": "erlang",
      "markers": [{"file": "rebar.config"}],
      "tests": ["test/**", "**/*_tests.erl", "**/*_SUITE.erl"],
      "program": ["rebar3"],
      "command": "{program} eunit",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "stack", "name": "stack test", "language": "Haskell", "group": "haskell",
      "markers": [{"file": "stack.yaml"}],
      "tests": ["test/**", "tests/**"],
      "program": ["stack"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "cabal", "name": "cabal test", "language": "Haskell", "group": "haskell",
      "markers": [{"file": "cabal.project"}, {"file": "*.cabal"}],
      "tests": ["test/**", "tests/**"],
      "program": ["cabal"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "dune", "name": "dune test", "language": "OCaml", "group": "ocaml",
      "markers": [{"file": "dune-project"}],
      "tests": ["test/**", "tests/**"],
      "program": ["dune"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "zig", "name": "zig build test", "language": "Zig", "group": "zig",
      "markers": [{"file": "build.zig"}],
      "tests": ["test/**", "tests/**"],
      "program": ["zig"],
      "command": "{program} build test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "gleam", "name": "gleam test", "language": "Gleam", "group": "gleam",
      "markers": [{"file": "gleam.toml"}],
      "tests": ["test/**"],
      "program": ["gleam"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "busted", "name": "busted", "language": "Lua", "group": "lua",
      "markers": [{"file": ".busted"}, {"file": "spec/*_spec.lua"}],
      "tests": ["spec/**", "**/*_spec.lua"],
      "program": ["busted"],
      "command": "{program} -o junit",
      "report": "stdout", "reader": "junit"
    },
    {
      "key": "testthat", "name": "testthat", "language": "R", "group": "r",
      "markers": [{"file": "tests/testthat/*.R"}, {"file": "tests/testthat/*.r"}],
      "tests": ["tests/**"],
      "program": ["Rscript"],
      "command": "{program} -e \"testthat::test_local(reporter = testthat::JunitReporter[['new']](file = '{report}'))\"",
      "report": "{report}", "reader": "junit"
    },
    {
      "key": "bats", "name": "Bats", "language": "Shell", "group": "shell",
      "markers": [{"file": "*.bats"}, {"file": "test/*.bats"}, {"file": "tests/*.bats"}],
      "tests": ["**/*.bats"],
      "program": ["bats"],
      "command": "{program} --tap --recursive .",
      "report": "stdout", "reader": "tap"
    },
    {
      "key": "lein", "name": "lein test", "language": "Clojure", "group": "clojure",
      "markers": [{"file": "project.clj"}],
      "tests": ["test/**"],
      "program": ["lein"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "clojure", "name": "Clojure test alias", "language": "Clojure", "group": "clojure",
      "markers": [{"file": "deps.edn", "contains": ":test"}],
      "tests": ["test/**"],
      "program": ["clojure"],
      "command": "{program} -M:test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "terraform", "name": "terraform test", "language": "Terraform", "group": "terraform",
      "markers": [{"file": "*.tftest.hcl"}, {"file": "tests/*.tftest.hcl"}],
      "tests": ["**/*.tftest.hcl"],
      "program": ["terraform"],
      "command": "{program} test",
      "report": "stdout", "reader": "exit"
    },
    {
      "key": "verify-workflow", "name": "the project's verify workflow", "language": "Any", "group": "workflow",
      "markers": [{"file": "mason.workflows.json", "contains": "\"verify\""}],
      "tests": [],
      "program": ["workflow:verify"],
      "command": "workflow:verify",
      "report": "stdout", "reader": "exit", "exclusive": true
    }
  ]
}
)mason_catalog";
}  // namespace mason::test_proof
