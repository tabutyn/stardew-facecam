#include "inference.hpp"
#include <xnnpack.h>
#include <pthreadpool.h>
#include <fp16.h>
#include <algorithm>
#include <array>
#include <cstring>
#include <fstream>
#include <functional>
#include <limits>
#include <numeric>
#include <span>
#include <stdexcept>
#include <string>
#include <vector>

namespace facecam {
namespace {
constexpr float inf = std::numeric_limits<float>::infinity();
constexpr size_t extra = (XNN_EXTRA_BYTES + sizeof(float) - 1) / sizeof(float);
struct Tensor {
    unsigned id;
    int slot;
    size_t offset;
    unsigned half, rank;
    size_t dims[4];
    size_t count() const { return std::accumulate(dims, dims + rank, size_t(1), std::multiplies<>()); }
};
enum class Op { Conv, Depthwise, MaxPool, Deconv, Add, Multiply, Pad, Relu, Prelu,
                Reshape, Transpose, Softmax, Sum, Bilinear, Nearest2x, Concat };
struct Node { Op op; unsigned inputs[3], output; uint32_t params[8]; };
struct Plan {
    size_t bytes;
    uint32_t crc;
    unsigned ids, slots;
    std::span<const Tensor> values;
    std::span<const Node> nodes;
};
#include "plans.inc"

void check(xnn_status status) {
    if (status != xnn_status_success)
        throw std::runtime_error("XNNPACK status " + std::to_string(int(status)));
}

// The build checks SHA-256. At runtime a size and CRC check prevents using
// stale graph offsets with changed data. Never interpret downloaded graphs.
uint32_t checksum(const std::vector<unsigned char>& data) {
    static constexpr auto table = [] {
        std::array<uint32_t,256> lookup{};
        for (unsigned n=0; n<256; ++n) {
            uint32_t v=n;
            for (unsigned b=0; b<8; ++b) v=(v>>1) ^ ((v&1) ? 0xedb88320u : 0u);
            lookup[n]=v;
        }
        return lookup;
    }();
    uint32_t crc=~0u;
    for (auto v : data) crc=(crc>>8) ^ table[(crc^v)&255];
    return ~crc;
}

struct Graph {
    xnn_subgraph_t g = nullptr;
    std::vector<uint32_t> ids;
    std::vector<const Tensor*> descriptions;
    explicit Graph(const Plan& plan) : ids(plan.ids, XNN_INVALID_VALUE_ID), descriptions(plan.ids) {
        check(xnn_create_subgraph(plan.slots, 0, &g));
    }
    ~Graph() { xnn_delete_subgraph(g); }
    Graph(const Graph&)=delete;

    uint32_t value(size_t rank, const size_t* shape, const float* data=nullptr, int slot=-1) {
        uint32_t id;
        check(xnn_define_tensor_value(g, xnn_datatype_fp32, rank, shape, data,
            slot < 0 ? XNN_INVALID_VALUE_ID : uint32_t(slot),
            slot < 0 ? 0u : slot == 0 ? XNN_VALUE_FLAG_EXTERNAL_INPUT : XNN_VALUE_FLAG_EXTERNAL_OUTPUT, &id));
        return id;
    }

    void add(const Node& n) {
        const auto* p=n.params;
        const auto a=ids[n.inputs[0]], b=ids[n.inputs[1]], c=ids[n.inputs[2]], y=ids[n.output];
        const auto& input=*descriptions[n.inputs[0]];
        const auto& out=*descriptions[n.output];
        const auto* d=input.dims;
        switch (n.op) {
        case Op::Conv:
        case Op::Depthwise: {
            const auto* k=descriptions[n.inputs[1]]->dims;
            const float lo=p[4] ? 0.f : -inf;
            const uint32_t same=p[5] ? XNN_FLAG_TENSORFLOW_SAME_PADDING : 0;
            if (n.op == Op::Conv)
                check(xnn_define_convolution_2d(g,0,0,0,0,uint32_t(k[1]),uint32_t(k[2]),
                    p[0],p[1],p[2],p[3],1,d[3],k[0],lo,inf,a,b,c,y,same));
            else
                check(xnn_define_depthwise_convolution_2d(g,0,0,0,0,uint32_t(k[1]),uint32_t(k[2]),
                    p[0],p[1],p[2],p[3],1,d[3],lo,inf,a,b,c,y,same));
            break;
        }
        case Op::MaxPool:
            check(xnn_define_max_pooling_2d(g,0,0,0,0,p[0],p[1],p[2],p[3],1,1,-inf,inf,a,y,
                p[4] ? XNN_FLAG_TENSORFLOW_SAME_PADDING : 0));
            break;
        case Op::Deconv:
            check(xnn_define_deconvolution_2d(g,0,0,0,0,0,0,2,2,2,2,1,1,1,d[3],out.dims[3],-inf,inf,a,b,c,y,0));
            break;
        case Op::Add: check(xnn_define_add2(g,-inf,inf,a,b,y,0)); break;
        case Op::Multiply: check(xnn_define_multiply2(g,-inf,inf,a,b,y,0)); break;
        case Op::Pad: {
            size_t pads[8];
            std::copy_n(p,8,pads);
            check(xnn_define_static_constant_pad(g,pads,pads+4,0.f,a,y,0));
            break;
        }
        case Op::Relu: check(xnn_define_clamp(g,0.f,inf,a,y,0)); break;
        case Op::Prelu: check(xnn_define_prelu(g,a,b,y,0)); break;
        case Op::Reshape: check(xnn_define_static_reshape(g,out.rank,out.dims,a,y,0)); break;
        case Op::Transpose: {
            size_t perm[4];
            std::copy_n(p,4,perm);
            check(xnn_define_static_transpose(g,4,perm,a,y,0));
            break;
        }
        case Op::Softmax: check(xnn_define_softmax(g,a,y,0)); break;
        case Op::Sum: {
            // These attention reductions span 16 or 64 elements. Multiplication
            // by the same power of two reverses the mean's binary scale.
            static constexpr float scale16[1+extra]={16}, scale64[1+extra]={64};
            const size_t axis=2, one=1;
            auto mean=value(out.rank,out.dims);
            check(xnn_define_static_mean(g,1,&axis,a,mean,XNN_FLAG_KEEP_DIMS));
            check(xnn_define_multiply2(g,-inf,inf,mean,value(1,&one,d[2]==16 ? scale16 : scale64),y,0));
            break;
        }
        case Op::Bilinear:
            check(xnn_define_static_resize_bilinear_2d(g,out.dims[1],out.dims[2],a,y,0)); break;
        case Op::Nearest2x: {
            // Replicate each pixel into a 2x2 block by broadcasting along
            // two singleton dimensions. This does not interpolate the image.
            const size_t rows[]={d[1],1,d[2],1,d[3]}, tiled[]={d[1],2,d[2],2,d[3]};
            const size_t stride[]={1,2,1,2,1};
            static constexpr float zeros[4+extra]={};
            auto view=value(5,rows), pixels=value(5,tiled);
            check(xnn_define_static_reshape(g,5,rows,a,view,0));
            check(xnn_define_add2(g,-inf,inf,view,value(5,stride,zeros),pixels,0));
            check(xnn_define_static_reshape(g,4,out.dims,pixels,y,0));
            break;
        }
        case Op::Concat: check(xnn_define_concatenate2(g,int(p[0]),a,b,y,0)); break;
        }
    }
};
}

struct Inference::Impl {
    std::vector<std::vector<float>> weights, io;
    std::unique_ptr<pthreadpool, decltype(&pthreadpool_destroy)> pool{nullptr,pthreadpool_destroy};
    std::unique_ptr<xnn_runtime, decltype(&xnn_delete_runtime)> runtime{nullptr,xnn_delete_runtime};

    Impl(const std::filesystem::path& file, int outputs, int threads) {
        const Plan& plan=file.filename()=="face.tflite" ? detectorPlan :
            file.filename()=="face_landmark.tflite" ? meshPlan : segmentPlan;
        std::ifstream stream(file,std::ios::binary | std::ios::ate);
        if (!stream || stream.tellg()!=std::streamoff(plan.bytes) || outputs+1!=int(plan.slots))
            throw std::runtime_error("Missing or incorrect FaceCam model");
        std::vector<unsigned char> bytes(plan.bytes);
        stream.seekg(0);
        if (!stream.read(reinterpret_cast<char*>(bytes.data()),std::streamsize(bytes.size())) || checksum(bytes)!=plan.crc)
            throw std::runtime_error("FaceCam model checksum mismatch");
        check(xnn_initialize(nullptr));
        if (threads>1) {
            pool.reset(pthreadpool_create(size_t(threads)));
            if (!pool) throw std::runtime_error("Inference worker allocation failed");
        }
        Graph graph(plan);
        io.resize(plan.slots);
        for (const auto& t:plan.values) {
            const float* data=nullptr;
            if (t.slot>=0) io[t.slot].resize(t.count()+extra);
            if (t.offset) {
                auto& dst=weights.emplace_back(t.count()+extra);
                auto* base=bytes.data()+t.offset;
                if (t.half) {
                    for (size_t i=0; i<t.count(); ++i) {
                        uint16_t v;
                        std::memcpy(&v,base+2*i,2);
                        dst[i]=fp16_ieee_to_fp32_value(v);
                    }
                } else std::memcpy(dst.data(),base,t.count()*sizeof(float));
                data=dst.data();
            }
            graph.ids[t.id]=graph.value(t.rank,t.dims,data,t.slot);
            graph.descriptions[t.id]=&t;
        }
        for (const auto& n:plan.nodes) graph.add(n);
        xnn_runtime_t rt=nullptr;
        check(xnn_create_runtime_v2(graph.g,pool.get(),0,&rt));
        runtime.reset(rt);
        std::vector<xnn_external_value> bindings;
        for (unsigned i=0;i<plan.slots;++i) bindings.push_back({i,io[i].data()});
        check(xnn_setup_runtime(rt,bindings.size(),bindings.data()));
    }
};

Inference::Inference(const std::filesystem::path& path,int outputs,int threads)
    : impl(std::make_unique<Impl>(path,outputs,threads)) {}
Inference::~Inference()=default;
float* Inference::tensor(int index,size_t count) const {
    auto& slot=impl->io.at(size_t(index+1));
    if (count!=slot.size()-extra) throw std::runtime_error("Incorrect FaceCam tensor dimensions");
    return slot.data();
}
void Inference::invoke() { check(xnn_invoke_runtime(impl->runtime.get())); }
}
