# Homebrew formula template for my-data-tui + mydb-cli
# Maintained in https://github.com/rogerwcpt/homebrew-my-data-tui
class MyDataTui < Formula
  desc "Fast multi-dialect SQL TUI (PostgreSQL & SQLite) and headless CLI with FK-aware JOIN autocompletion"
  homepage "https://github.com/rogerwcpt/weissdigital-my-data-tui"
  license "MIT"

  on_macos do
    on_arm do
      url "https://github.com/rogerwcpt/weissdigital-my-data-tui/releases/download/v0.3.1/my-data-tui-0.3.1-osx-arm64.tar.gz"
      sha256 "REPLACE_WITH_OSX_ARM64_SHA256"
    end
  end

  on_linux do
    on_intel do
      url "https://github.com/rogerwcpt/weissdigital-my-data-tui/releases/download/v0.3.1/my-data-tui-0.3.1-linux-x64.tar.gz"
      sha256 "REPLACE_WITH_LINUX_X64_SHA256"
    end
  end

  def install
    bin.install "my-data-tui"
    bin.install "mydb-cli"
    bin.install_symlink "my-data-tui" => "mydb"
  end

  test do
    assert_predicate bin/"my-data-tui", :executable?
    assert_predicate bin/"mydb", :executable?
    assert_predicate bin/"mydb-cli", :executable?
    assert_match "my-data-tui", shell_output("#{bin}/my-data-tui --help")
    assert_match "mydb-cli", shell_output("#{bin}/mydb-cli --help")
  end
end
