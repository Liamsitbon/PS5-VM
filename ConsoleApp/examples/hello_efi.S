    .section .text,"ax",@progbits
    .globl _start
    .balign 4
_start:
    addi sp, sp, -16
    sw ra, 12(sp)
    lw a0, 44(a1)           # SystemTable->ConOut
    lw t0, 4(a0)            # ConOut->OutputString
    la a1, greeting
    jalr t0
    lw ra, 12(sp)
    addi sp, sp, 16
    ret

    .balign 2
greeting:
    .half 'H','e','l','l','o',' ','f','r','o','m',' ','R','V','3','2',' ','E','F','I','!',13,10,0
