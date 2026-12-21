#pragma once
#include <cstddef>
#include <filesystem>
#include <memory>

namespace facecam {
class Inference {
public:
    explicit Inference(const std::filesystem::path& file, int outputs, int threads = 1);
    ~Inference();
    float* tensor(int index, std::size_t count) const;
    void invoke();
private:
    struct Impl;
    std::unique_ptr<Impl> impl;
};
}
