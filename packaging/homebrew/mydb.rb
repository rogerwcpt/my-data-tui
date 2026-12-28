# Homebrew formula template for mydb + mydb-cli
# Update version and sha256 values from SHA256SUMS on each GitHub Release.
class Mydb < Formula
  desc "Fast multi-dialect SQL TUI (PostgreSQL & SQLite) and headless CLI with FK-aware JOIN autocompletion"
  homepage "https://github.com/rogerwcpt/weissdigital-my-data-tui"
  version "0.3.0"
  license "MIT"

  on_macos do
    if Hardware::CPU.arm?
      url "https://github.com/rogerwcpt/weissdigital-my-data-tui/releases/download/v#{version}/mydb-#{version}-osx-arm64.tar.gz"
      sha256 "REPLACE_WITH_OSX_ARM64_SHA256"
    end
  end

  on_linux do
    if Hardware::CPU.intel?
      url "https://github.com/rogerwcpt/weissdigital-my-data-tui/releases/download/v#{version}/mydb-#{version}-linux-x64.tar.gz"
      sha256 "REPLACE_WITH_LINUX_X64_SHA256"
    end
  end

  def install
    bin.install "mydb"
    bin.install "mydb-cli"
  end

  test do
    assert_match "mydb-cli", shell_output("#{bin}/mydb-cli --help")
    assert_match "mydb", shell_output("#{bin}/mydb --help")
  end
end
