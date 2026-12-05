    .section .text,"ax",@progbits
    .globl _start
    .balign 4
_start:
    addi sp, sp, -48
    sw ra, 44(sp)
    sw s0, 40(sp)
    sw s1, 36(sp)
    sw s2, 32(sp)
    mv s0, a1
    lw s1, 36(s0)        # SystemTable->ConIn
    lw s2, 44(s0)        # SystemTable->ConOut

    mv a0, s1
    li a1, 0
    lw t0, 0(s1)        # ConIn->Reset
    jalr t0
    bnez a0, fail
    mv a0, s1
    mv a1, sp
    lw t0, 4(s1)        # ConIn->ReadKeyStroke with no input queued
    jalr t0
    li t0, 0x80000006   # EFI_NOT_READY
    bne a0, t0, fail

    mv a0, s2
    la a1, ask
    lw t0, 4(s2)        # ConOut->OutputString
    jalr t0
    lw t1, 8(s1)        # ConIn->WaitForKey
    sw t1, 4(sp)
    lw t0, 60(s0)       # SystemTable->BootServices
    lw t0, 72(t0)       # BootServices->CheckEvent
    mv a0, t1
    jalr t0
    li t0, 0x80000006
    bne a0, t0, fail

    jal ra, next_key
    bnez a0, fail
    lhu t0, 0(sp)        # EFI_INPUT_KEY.ScanCode
    li t1, 4             # Left arrow
    bne t0, t1, fail
    lhu t0, 2(sp)
    bnez t0, fail

    jal ra, next_key
    bnez a0, fail
    lhu t0, 0(sp)
    bnez t0, fail
    lhu t0, 2(sp)        # EFI_INPUT_KEY.UnicodeChar
    li t1, 'q'
    bne t0, t1, fail
    mv a0, s2
    la a1, passed
    lw t0, 4(s2)
    jalr t0
    j done

fail:
    li a0, 1
done:
    lw s2, 32(sp)
    lw s1, 36(sp)
    lw s0, 40(sp)
    lw ra, 44(sp)
    addi sp, sp, 48
    ret

next_key:
    addi sp, sp, -16
    sw ra, 12(sp)
    lw t0, 60(s0)
    lw t0, 60(t0)        # BootServices->WaitForEvent
    li a0, 1
    addi a1, sp, 20      # An array containing the console key event
    addi a2, sp, 24      # Writable event index
    jalr t0
    bnez a0, key_done
    lw t0, 24(sp)
    bnez t0, key_error
    mv a0, s1
    addi a1, sp, 16      # Caller EFI_INPUT_KEY
    lw t0, 4(s1)
    jalr t0
    j key_done
key_error:
    li a0, 1
key_done:
    lw ra, 12(sp)
    addi sp, sp, 16
    ret

    .balign 2
ask:
    .half 'P','r','e','s','s',' ','L','e','f','t',',',' ','t','h','e','n',' ','q',13,10,0
passed:
    .half 'E','F','I',' ','k','e','y','b','o','a','r','d',' ','O','K',13,10,0
