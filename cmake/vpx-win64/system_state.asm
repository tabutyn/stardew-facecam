; Copyright (c) 2010 The WebM project authors. All Rights Reserved.
; BSD license and patent grant: third_party/media-licenses/libvpx-*.txt.
; MASM syntax adaptation of vpx_ports/float_control_word.asm and emms_mmx.asm.
; The getter zero-extends the documented unsigned-short return value.
.code
vpx_winx64_fldcw PROC FRAME
    sub rsp, 8
    .allocstack 8
    .endprolog
    mov word ptr [rsp], cx
    fldcw word ptr [rsp]
    add rsp, 8
    ret
vpx_winx64_fldcw ENDP
vpx_winx64_fstcw PROC FRAME
    sub rsp, 8
    .allocstack 8
    .endprolog
    fstcw word ptr [rsp]
    movzx eax, word ptr [rsp]
    add rsp, 8
    ret
vpx_winx64_fstcw ENDP
vpx_clear_system_state PROC
    emms
    ret
vpx_clear_system_state ENDP
END
